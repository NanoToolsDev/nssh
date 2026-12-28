using System.Text.Json;

namespace nssh.Models;

public sealed class VaultData
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherData { get; set; } // Kept for other apps that share the vault.
    public List<HostGroup> Groups { get; set; } = new();
    public List<SavedHost> Hosts { get; set; } = new();
    public List<Credential> Credentials { get; set; } = new();
    public List<PortTunnel> Tunnels { get; set; } = new();
    public List<Snippet> Snippets { get; set; } = new();
    public bool DefaultSnippetsAdded { get; set; }
    public VaultOptions Options { get; set; } = new();
}

public sealed class HostGroup
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherData { get; set; } // Kept for other apps that share the vault.
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = "Group";
    public override string ToString() => Name;
}

public sealed class SavedHost
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherData { get; set; } // Kept for other apps that share the vault.
    public string? DetectedOs { get; set; }
    public string? DeviceType { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New host";
    public string Address { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Method { get; set; } = "SSH";
    public string SerialPort { get; set; } = "COM1";
    public int BaudRate { get; set; } = 9600;
    public Guid? GroupId { get; set; }
    public Guid? CredentialId { get; set; }
    public Guid? JumpHostId { get; set; } // Null means a direct connection.
    public string? PinnedHostKey { get; set; }
    public bool Favorite { get; set; }
    public bool Monitor { get; set; } = true;
    public override string ToString() => $"{Name} ({Address}:{Port})";
}

public sealed class Credential
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherData { get; set; } // Kept for other apps that share the vault.
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Credential";
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string PrivateKey { get; set; } = "";
    public string KeyPassphrase { get; set; } = "";
    public bool UsePrivateKey { get; set; }
    public override string ToString() => Name;
    internal bool Wiped { get; private set; }

    // Overwrites the secrets in memory. Only for a vault that is being locked.
    internal void Wipe()
    {
        Wiped = true;
        foreach (string? secret in new[] { Password, PrivateKey, KeyPassphrase })
            if (secret?.Length > 1) // .NET shares one-character strings, so those are only dropped.
                System.Runtime.InteropServices.MemoryMarshal.AsMemory(secret.AsMemory()).Span.Clear();
        Password = PrivateKey = KeyPassphrase = "";
    }
}

public sealed class Snippet
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherData { get; set; } // Kept for other apps that share the vault.
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public string Command { get; set; } = "";
    public Guid? GroupId { get; set; } // Null means all hosts.
}

public sealed class PortTunnel
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherData { get; set; } // Kept for other apps that share the vault.
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public Guid HostId { get; set; }                 // The server the tunnel goes through.
    public string Address { get; set; } = "";        // The destination, as that server sees it.
    public int Port { get; set; }
    public int LocalPort { get; set; }
    public string OpenWith { get; set; } = "Nothing";
}

public sealed class VaultOptions
{
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherData { get; set; } // Kept for other apps that share the vault.
    public int AutoLockMinutes { get; set; } = 0;
    public bool LockWithWindows { get; set; }
    public bool TrackAvailability { get; set; } = true;
    public string LocalSftpDirectory { get; set; } = "";
}

public sealed class LocalSettings
{
    public string LastPath { get; set; } = "";
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
    public int TerminalFontSize { get; set; } = 14;
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nssh", "settings.json");

    public static LocalSettings Load()
    {
        try { return JsonSerializer.Deserialize<LocalSettings>(File.ReadAllText(SettingsPath)) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this));
    }
}

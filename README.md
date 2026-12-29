# nssh

A small, free SSH manager for Windows. SSH, Remote Desktop, file transfer and serial console in one window, with an encrypted vault for your logins.

![nssh with an SSH terminal open](docs/nssh.png)

**[Website](https://n-tools.pages.dev/nssh)** | **[Download nssh](https://github.com/NanoToolsDev/nssh/releases/latest/download/nssh.msi)** for 64-bit Windows 10 and 11

Windows may say "Windows protected your PC", because the installer is not signed yet. Select **More info**, then **Run anyway**. Each release lists the installer's SHA-256 hash, so you can check your download.

## What it does

- **SSH terminals** in tabs, next to local PowerShell
- **Remote Desktop** in tabs, with a menu for Ctrl + Alt + Del and Windows key shortcuts
- **File transfer** between your PC and a server, or straight between two servers
- **Jump hosts** and **tunnels** for servers you cannot reach directly
- **Serial console** for switches and other devices
- **Snippets** for the commands you run every week
- **Groups, search, system logos and availability dots** for long host lists

## Security

- The vault is encrypted with AES-256-GCM. The key comes from your vault password through Argon2id (256 MB, 3 passes).
- There is no account and no cloud service. The vault is one file, and you choose where it goes.
- nssh saves each SSH server's identity key on the first connection and refuses to connect if it changes.
- It locks after a set time, or when Windows locks, and clears the key and saved passwords from memory.
- Automatic unlock is optional and off by default. If you turn it on, anyone who can use your Windows account can open the vault.
- Like any password app, nssh cannot protect an unlocked vault from malware running on your PC.
- nssh has not had an independent security review.

If you forget your vault password, nobody can recover it.

To report a security problem, see [SECURITY.md](SECURITY.md).

## Build it

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/NanoToolsDev/nssh
cd nssh
dotnet run
```

## License

nssh is free software under the [GNU General Public License v3](LICENSE). It comes with no warranty.

The open source parts it uses are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). System names and logos belong to their owners and only show what a host is running. nssh is not affiliated with them.

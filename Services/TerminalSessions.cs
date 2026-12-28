using System.Diagnostics;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text;
using Renci.SshNet;
using nssh.Models;

namespace nssh.Services;

public interface ITerminalSession : IDisposable
{
    event Action<string>? Output;
    event Action<string>? Ended;
    Task StartAsync();
    void Send(string input);
    void Resize(int columns, int rows);
}

public sealed class SshTerminalSession : ITerminalSession
{
    private readonly SavedHost _host;
    private readonly Credential _credential;
    private readonly Func<string, Task<bool>> _verifyHostKey;
    private SshClient? _client;
    private readonly JumpRoute? _jump;
    private IDisposable? _tunnel;
    private ShellStream? _shell;
    private readonly Utf8Text _text = new();
    private readonly CancellationTokenSource _cancel = new();
    private int _columns = 100, _rows = 30;
    public event Action<string>? Output;
    public event Action<string>? Ended;

    public SshTerminalSession(SavedHost host, Credential credential, Func<string, Task<bool>> verifyHostKey, JumpRoute? jump = null)
    { _host = host; _credential = credential; _verifyHostKey = verifyHostKey; _jump = jump; }

    public event Action<string>? OsDetected;
    private volatile bool _live;
    public bool IsLive => _live;
    public event Action? Stopped;
    public Guid HostId => _host.Id;

    private void DetectOs()
    {
        try
        {
            if (_client is not { } client) return;
            string os = DeviceTypes.FromGreeting(client.ConnectionInfo.ServerVersion ?? "");
            if (os.Length == 0) os = DeviceTypes.FromUnix(Ask(client, DeviceTypes.UnixQuestion));
            if (os.Length == 0) os = DeviceTypes.FromVersion(Ask(client, "show version"));
            if (os.Length == 0) os = DeviceTypes.FromVersion(Ask(client, "get system status"));
            os = new string(os.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(20).ToArray());
            if (os.Length > 0) OsDetected?.Invoke(os);
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("OS detection failed: " + e.Message); }
    }

    private static string Ask(SshClient client, string question)
    {
        try
        {
            using var command = client.CreateCommand(question);
            command.CommandTimeout = TimeSpan.FromSeconds(5);
            string output = command.Execute();
            return output + "\n" + command.Error;
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("OS question failed: " + e.Message); return ""; }
    }

    public async Task StartAsync()
    {
        var token = _cancel.Token;
        var (client, tunnel) = await SshConnectionFactory.ConnectAsync(info => new SshClient(info), _host, _credential, _jump, _verifyHostKey);
        if (token.IsCancellationRequested) { client.Dispose(); tunnel?.Dispose(); return; }
        _client = client;
        _tunnel = tunnel;
        await Task.Run(() => _shell = client.CreateShellStream("xterm-256color", (uint)_columns, (uint)_rows, 0, 0, 32768));
        _live = true;
        _ = Task.Run(() => { try { ReadLoop(token); } finally { _live = false; Stopped?.Invoke(); } });
        _ = Task.Run(DetectOs);
    }

    private void ReadLoop(CancellationToken token)
    {
        try
        {
            var bytes = new byte[16384];
            while (!token.IsCancellationRequested && _shell is not null)
            {
                int n = _shell.Read(bytes, 0, bytes.Length);
                if (n <= 0) break;
                Output?.Invoke(_text.Read(bytes, n));
            }
            if (!token.IsCancellationRequested) Ended?.Invoke(_client?.IsConnected == true ? "SSH session closed." : "Connection lost.");
        }
        catch (Exception e) { if (!token.IsCancellationRequested) Ended?.Invoke(e.Message); }
    }

    public void Send(string input)
    {
        try { if (_shell is not null) { var bytes = Encoding.UTF8.GetBytes(input); _shell.Write(bytes, 0, bytes.Length); _shell.Flush(); } }
        catch (Exception e) { Ended?.Invoke(e.Message); }
    }
    public void Resize(int columns, int rows)
    {
        _columns = Math.Clamp(columns, 2, 400); _rows = Math.Clamp(rows, 1, 200);
        try { _shell?.ChangeWindowSize((uint)_columns, (uint)_rows, 0, 0); } catch { }
    }
    public void Dispose()
    {
        _cancel.Cancel();
        try { _shell?.Dispose(); _client?.Disconnect(); } catch { }
        _client?.Dispose(); _tunnel?.Dispose(); _cancel.Dispose();
    }
}

// Keeps characters whole when their bytes arrive in two reads.
internal sealed class Utf8Text
{
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();

    public string Read(byte[] bytes, int count)
    {
        var chars = new char[Encoding.UTF8.GetMaxCharCount(count)];
        int length = _decoder.GetChars(bytes, 0, count, chars, 0, false);
        return new string(chars, 0, length);
    }
}

public sealed class HostKeyChangedException(string message) : Exception(message);

public sealed record JumpRoute(SavedHost Host, Credential Credential, Func<string, Task<bool>> Verify);

// The jump host connection and its private port. Close it after the connection that uses it.
internal sealed class JumpTunnel(SshClient gate, ForwardedPortLocal port) : IDisposable
{
    public void Dispose() => _ = Task.Run(() =>
    {
        try { port.Dispose(); } catch { }
        try { gate.Dispose(); } catch { }
    });
}

public static class SshConnectionFactory
{
    public static async Task<T> ConnectAsync<T>(Func<T> create, SavedHost host, Func<string, Task<bool>> verify) where T : BaseClient
    {
        if (string.IsNullOrEmpty(host.PinnedHostKey))
        {
            // Fetch the key and disconnect before any login, so the prompt has no time limit.
            string? offered = null;
            using (var probe = create())
            {
                probe.HostKeyReceived += (_, e) => { offered = "SHA256:" + e.FingerPrintSHA256; e.CanTrust = false; };
                try { await Task.Run(() => probe.Connect()); }
                catch when (offered is not null) { }
            }
            if (offered is null) throw new InvalidOperationException("The server did not send a host key.");
            if (!await verify(offered)) throw new InvalidOperationException("The host key was not trusted, so nssh did not connect.");
        }

        string pinned = host.PinnedHostKey ?? "";
        string? changed = null;
        var client = create();
        client.KeepAliveInterval = TimeSpan.FromSeconds(30);
        client.HostKeyReceived += (_, e) =>
        {
            string key = "SHA256:" + e.FingerPrintSHA256;
            e.CanTrust = pinned.Length > 0 && key == pinned;
            if (!e.CanTrust) changed = key;
        };
        try { await Task.Run(() => client.Connect()); return client; }
        catch
        {
            client.Dispose();
            if (changed is null) throw;
            throw new HostKeyChangedException(
                $"The host key for {host.Address}:{host.Port} has CHANGED.\n\nSaved: {pinned}\nOffered: {changed}\n\n" +
                "Someone may be intercepting the connection, or the server may have been reinstalled. nssh did not connect or send your password.\n\n" +
                "Only if you are sure the change is expected, edit the host and tick \"Forget saved SSH host key\".");
        }
    }

    // Direct, or through a jump host. Both servers must show their own trusted host key.
    public static async Task<(T Client, IDisposable? Tunnel)> ConnectAsync<T>(Func<ConnectionInfo, T> create, SavedHost host, Credential credential,
        JumpRoute? jump, Func<string, Task<bool>> verify) where T : BaseClient
    {
        if (jump is null) return (await ConnectAsync(() => create(Create(host, credential)), host, verify), null);

        SshClient gate;
        try { gate = await ConnectAsync(() => new SshClient(Create(jump.Host, jump.Credential)), jump.Host, jump.Verify); }
        catch (Exception e) when (e is not HostKeyChangedException)
        { throw new InvalidOperationException($"Could not connect to the jump host {jump.Host.Name}: {e.Message}", e); }

        string? problem = null;
        try
        {
            // Only this PC can use the port, and it reaches nothing except this one server.
            var port = new ForwardedPortLocal("127.0.0.1", 0, host.Address, (uint)host.Port);
            port.Exception += (_, e) => problem = e.Exception.Message;
            gate.AddForwardedPort(port);
            port.Start();
            var client = await ConnectAsync(() => create(Create(host, credential, "127.0.0.1", (int)port.BoundPort)), host, verify);
            return (client, new JumpTunnel(gate, port));
        }
        catch (Exception e)
        {
            _ = Task.Run(() => { try { gate.Dispose(); } catch { } });
            if (problem is null || e is HostKeyChangedException or Renci.SshNet.Common.SshAuthenticationException) throw;
            throw new InvalidOperationException($"{jump.Host.Name} could not reach {host.Name} ({host.Address}:{host.Port}): {problem}", e);
        }
    }

    public static ConnectionInfo Create(SavedHost host, Credential credential, string? address = null, int? port = null)
    {
        if (credential.Wiped) throw new InvalidOperationException("The vault was locked, so nssh did not connect.");
        AuthenticationMethod auth;
        if (credential.UsePrivateKey)
        {
            if (string.IsNullOrWhiteSpace(credential.PrivateKey)) throw new InvalidOperationException("Private key is empty.");
            using var keyBytes = new MemoryStream(Encoding.UTF8.GetBytes(credential.PrivateKey));
            var key = string.IsNullOrEmpty(credential.KeyPassphrase)
                ? new PrivateKeyFile(keyBytes) : new PrivateKeyFile(keyBytes, credential.KeyPassphrase);
            auth = new PrivateKeyAuthenticationMethod(credential.UserName, key);
        }
        else auth = new PasswordAuthenticationMethod(credential.UserName, credential.Password);
        return new ConnectionInfo(address ?? host.Address, port ?? host.Port, credential.UserName, auth) { Timeout = TimeSpan.FromSeconds(10) };
    }
}

public sealed class SerialTerminalSession : ITerminalSession
{
    private readonly SavedHost _host;
    private SerialPort? _port;
    private readonly Utf8Text _text = new();
    private readonly CancellationTokenSource _cancel = new();
    public event Action<string>? Output;
    public event Action<string>? Ended;
    public SerialTerminalSession(SavedHost host) => _host = host;
    public Task StartAsync()
    {
        _port = new SerialPort(_host.SerialPort, _host.BaudRate, Parity.None, 8, StopBits.One)
        { Handshake = Handshake.None, ReadTimeout = 500 };
        _port.Open();
        _ = Task.Run(() =>
        {
            var bytes = new byte[8192];
            while (!_cancel.IsCancellationRequested && _port.IsOpen)
            {
                try
                {
                    int n = _port.BaseStream.Read(bytes, 0, bytes.Length);
                    if (n > 0) Output?.Invoke(_text.Read(bytes, n));
                }
                catch (TimeoutException) { }
                catch (Exception e) { if (!_cancel.IsCancellationRequested) Ended?.Invoke(e.Message); break; }
            }
        });
        return Task.CompletedTask;
    }
    public void Send(string input) { try { _port?.Write(input); } catch (Exception e) { Ended?.Invoke(e.Message); } }
    public void Resize(int columns, int rows) { }
    public void Dispose() { _cancel.Cancel(); _port?.Dispose(); _cancel.Dispose(); }
}

// Uses the native Windows pseudoconsole API, not redirected line-based PowerShell.
public sealed class WindowsPtySession : ITerminalSession
{
    private IntPtr _pty;
    private IntPtr _process;
    private IntPtr _thread;
    private FileStream? _input;
    private FileStream? _output;
    private readonly Utf8Text _text = new();
    private IntPtr _attributeList;
    private int _ended;
    private void End(string message)
    {
        if (!_disposed && Interlocked.Exchange(ref _ended, 1) == 0) Ended?.Invoke(message);
    }
    private int _columns = 100, _rows = 30;
    private bool _disposed;
    public event Action<string>? Output;
    public event Action<string>? Ended;

    public Task StartAsync()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("ConPTY needs Windows.");
        if (!Native.CreatePipe(out IntPtr inRead, out IntPtr inWrite, IntPtr.Zero, 0) ||
            !Native.CreatePipe(out IntPtr outRead, out IntPtr outWrite, IntPtr.Zero, 0))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            int code = Native.CreatePseudoConsole(new Native.COORD((short)_columns, (short)_rows), inRead, outWrite, 0, out _pty);
            if (code != 0) throw new InvalidOperationException($"CreatePseudoConsole failed: 0x{code:X8}");
            Native.CloseHandle(inRead); inRead = IntPtr.Zero;
            Native.CloseHandle(outWrite); outWrite = IntPtr.Zero;
            IntPtr size = IntPtr.Zero;
            Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            _attributeList = Marshal.AllocHGlobal(size);
            if (!Native.InitializeProcThreadAttributeList(_attributeList, 1, 0, ref size))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (!Native.UpdateProcThreadAttribute(_attributeList, 0, (IntPtr)0x00020016, _pty,
                (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var startup = new Native.STARTUPINFOEX { StartupInfo = new Native.STARTUPINFO { cb = Marshal.SizeOf<Native.STARTUPINFOEX>(), dwFlags = 0x00000100 }, lpAttributeList = _attributeList };
            string exe = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
            string command = $"\"{exe}\" -NoLogo";
            if (!Native.CreateProcessW(null, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, false,
                0x00080000 | 0x00000400, IntPtr.Zero, null, ref startup, out var pi))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            _process = pi.hProcess; _thread = pi.hThread;
            int processId = pi.dwProcessId;
            _ = Task.Run(async () =>
            {
                using var shell = Process.GetProcessById(processId);
                await shell.WaitForExitAsync();
                await Task.Delay(200);
                End("PowerShell exited.");
            });
            _input = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(inWrite, true), FileAccess.Write, 4096, false);
            inWrite = IntPtr.Zero;
            _output = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(outRead, true), FileAccess.Read, 4096, false);
            outRead = IntPtr.Zero;
            _ = Task.Run(async () =>
            {
                try
                {
                    byte[] bytes = new byte[8192];
                    while (!_disposed)
                    {
                        int count = await _output.ReadAsync(bytes);
                        if (count == 0) break;
                        Output?.Invoke(_text.Read(bytes, count));
                    }
                    End("PowerShell exited.");
                }
                catch (Exception e) { if (!_disposed) Ended?.Invoke(e.Message); }
            });
        }
        finally
        {
            if (inRead != IntPtr.Zero) Native.CloseHandle(inRead);
            if (outWrite != IntPtr.Zero) Native.CloseHandle(outWrite);
            if (inWrite != IntPtr.Zero) Native.CloseHandle(inWrite);
            if (outRead != IntPtr.Zero) Native.CloseHandle(outRead);
        }
        return Task.CompletedTask;
    }

    public void Send(string input)
    {
        try { if (_input is not null) { byte[] bytes = Encoding.UTF8.GetBytes(input); _input.Write(bytes); _input.Flush(); } }
        catch (Exception e) { if (!_disposed) Ended?.Invoke(e.Message); }
    }
    public void Resize(int columns, int rows)
    {
        _columns = Math.Clamp(columns, 2, 400); _rows = Math.Clamp(rows, 1, 200);
        if (_pty != IntPtr.Zero) Native.ResizePseudoConsole(_pty, new Native.COORD((short)_columns, (short)_rows));
    }
    public void Dispose()
    {
        _disposed = true;
        _input?.Dispose(); _output?.Dispose();
        if (_pty != IntPtr.Zero) { Native.ClosePseudoConsole(_pty); _pty = IntPtr.Zero; }
        if (_process != IntPtr.Zero) { Native.CloseHandle(_process); _process = IntPtr.Zero; }
        if (_thread != IntPtr.Zero) { Native.CloseHandle(_thread); _thread = IntPtr.Zero; }
        if (_attributeList != IntPtr.Zero) { Native.DeleteProcThreadAttributeList(_attributeList); Marshal.FreeHGlobal(_attributeList); _attributeList = IntPtr.Zero; }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct COORD { public short X, Y; public COORD(short x, short y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] public struct STARTUPINFO
        {
            public int cb; public string? lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }
        [StructLayout(LayoutKind.Sequential)] public struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
        [StructLayout(LayoutKind.Sequential)] public struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreatePipe(out IntPtr read, out IntPtr write, IntPtr attrs, int size);
        [DllImport("kernel32.dll")] public static extern int CreatePseudoConsole(COORD size, IntPtr input, IntPtr output, int flags, out IntPtr hpc);
        [DllImport("kernel32.dll")] public static extern int ResizePseudoConsole(IntPtr hpc, COORD size);
        [DllImport("kernel32.dll")] public static extern void ClosePseudoConsole(IntPtr hpc);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")] public static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CreateProcessW(string? applicationName, StringBuilder commandLine, IntPtr processAttrs, IntPtr threadAttrs,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, int flags, IntPtr environment, string? currentDirectory,
            ref STARTUPINFOEX startupInfo, out PROCESS_INFORMATION processInformation);
    }
}

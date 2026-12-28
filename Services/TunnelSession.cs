using System.Net;
using System.Net.Sockets;
using Renci.SshNet;
using nssh.Models;

namespace nssh.Services;

// One running tunnel: a port on this PC that leads to one address behind an SSH server.
public sealed class TunnelSession : IDisposable
{
    private readonly SshClient _client;
    private readonly IDisposable? _jump;
    private readonly ForwardedPortLocal _port;
    private int _disposed;
    public event Action? Lost;
    public event Action<string>? Problem;
    public bool IsConnected => _disposed == 0 && _client.IsConnected;

    private TunnelSession(SshClient client, IDisposable? jump, ForwardedPortLocal port)
    {
        _client = client; _jump = jump; _port = port;
        _client.ErrorOccurred += (_, _) => { if (_disposed == 0) Lost?.Invoke(); };
        _port.Exception += (_, e) => { if (_disposed == 0) Problem?.Invoke(e.Exception.Message); };
    }

    public static async Task<TunnelSession> StartAsync(PortTunnel tunnel, SavedHost host, Credential credential, JumpRoute? route, Func<string, Task<bool>> verify)
    {
        CheckLocalPort(tunnel.LocalPort);
        var (client, jump) = await SshConnectionFactory.ConnectAsync(info => new SshClient(info), host, credential, route, verify);
        try
        {
            // 127.0.0.1 keeps the port private to this PC.
            var port = new ForwardedPortLocal("127.0.0.1", (uint)tunnel.LocalPort, tunnel.Address, (uint)tunnel.Port);
            client.AddForwardedPort(port);
            var session = new TunnelSession(client, jump, port);
            await Task.Run(() => port.Start());
            return session;
        }
        catch { client.Dispose(); jump?.Dispose(); throw; }
    }

    private static void CheckLocalPort(int port)
    {
        try { var test = new TcpListener(IPAddress.Loopback, port); test.Start(); test.Stop(); }
        catch (SocketException) { throw new InvalidOperationException($"Local port {port} is already in use or reserved by Windows. Edit the tunnel and choose another one."); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _ = Task.Run(() =>
        {
            try { _port.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
            _jump?.Dispose();
        });
    }
}
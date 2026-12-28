using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using nssh.Models;
using nssh.Services;

namespace nssh.Views;

// The Tunnels tab.
public partial class MainWindow
{
    private const string PlayIcon = "M4,2L14,8L4,14Z";
    private const string StopIcon = "M3,3H13V13H3Z";
    private const string OpenIcon = "M9,2H14V7L12,5L7,10L6,9L11,4ZM2,4H7V6H4V12H10V9H12V14H2Z";
    private const string PencilIcon = "M2,11L11,2L14,5L5,14H2Z";
    private const string TrashIcon = "M6,1H10V3H14V5H2V3H6ZM3,6H13L12,15H4Z";
    private static readonly string[] OpenChoices = { "Nothing", "Browser (https)", "Browser (http)", "Remote Desktop" };

    private readonly Dictionary<Guid, TunnelSession> _tunnels = new();
    private readonly HashSet<Guid> _startingTunnels = new();
    private readonly Dictionary<Guid, string> _tunnelProblems = new();
    private readonly StackPanel _tunnelList = new() { Spacing = 8 };
    private TextBlock? _tunnelsLabel;
    private TabItem? _tunnelTab;

    private Button TunnelsButton()
    {
        var button = Tool("Tunnels", "M1,4H5V7H11V4H15V12H11V9H5V12H1Z", "Reach web pages and services through a server", OpenTunnels);
        _tunnelsLabel = (TextBlock)((StackPanel)button.Content!).Children[1];
        return button;
    }

    private void OpenTunnels()
    {
        if (_vault is null) return;
        if (_tunnelTab is null || !_tabs.Contains(_tunnelTab))
        {
            (_tunnelList.Parent as ScrollViewer)?.SetValue(ContentControl.ContentProperty, null);
            var add = Tool("New tunnel", "M7,2H9V7H14V9H9V14H7V9H2V7H7Z", "Add a tunnel", () => _ = EditTunnel(null), "primary");
            add.HorizontalAlignment = HorizontalAlignment.Left;
            add.Margin = new Thickness(0, 0, 0, 12);
            var page = new DockPanel { Margin = new Thickness(16) };
            DockPanel.SetDock(add, Dock.Top);
            page.Children.Add(add);
            page.Children.Add(new ScrollViewer { Content = _tunnelList });
            var tab = new TabItem { Tag = page };
            // Closing the tab leaves tunnels running. The toolbar shows how many there are.
            tab.Header = TabHeader("Tunnels", () => _tabs.Remove(tab));
            _tunnelTab = tab;
            _tabs.Add(tab);
        }
        ShowTunnels();
        if (_tabControl is not null) _tabControl.SelectedItem = _tunnelTab;
    }

    private void ShowTunnels()
    {
        if (_tunnelsLabel is not null) _tunnelsLabel.Text = _tunnels.Count > 0 ? $"Tunnels ({_tunnels.Count})" : "Tunnels";
        _tunnelList.Children.Clear();
        if (_vault is null) return;
        if (_vault.Data.Tunnels.Count == 0)
            _tunnelList.Children.Add(new TextBlock { Text = "No tunnels yet. Add one to open a web page, Remote Desktop or another service that only a server can reach.", Foreground = new SolidColorBrush(Color.Parse("#8B95A7")), TextWrapping = TextWrapping.Wrap });
        foreach (var tunnel in _vault.Data.Tunnels.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)) _tunnelList.Children.Add(TunnelRow(tunnel));
    }

    private Control TunnelRow(PortTunnel tunnel)
    {
        bool running = _tunnels.ContainsKey(tunnel.Id), starting = _startingTunnels.Contains(tunnel.Id);
        string? problem = _tunnelProblems.GetValueOrDefault(tunnel.Id);
        string through = _vault?.Data.Hosts.FirstOrDefault(h => h.Id == tunnel.HostId)?.Name ?? "a deleted host";

        var words = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(new TextBlock { Text = tunnel.Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold });
        words.Children.Add(new TextBlock { Text = $"localhost:{tunnel.LocalPort}  ->  {tunnel.Address}:{tunnel.Port}  via {through}", FontSize = 11.5, Foreground = new SolidColorBrush(Color.Parse("#8B95A7")), TextWrapping = TextWrapping.Wrap });
        if (problem is not null) words.Children.Add(new TextBlock { Text = problem, FontSize = 11.5, Foreground = new SolidColorBrush(Color.Parse("#FF7B72")), TextWrapping = TextWrapping.Wrap });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (running && tunnel.OpenWith != "Nothing") buttons.Children.Add(Tool("Open", OpenIcon, "Open with " + tunnel.OpenWith, () => OpenThroughTunnel(tunnel), "primary"));
        if (running) buttons.Children.Add(Tool("Stop", StopIcon, "Stop this tunnel", () => StopTunnel(tunnel)));
        else
        {
            var start = Tool(starting ? "Connecting..." : "Start", PlayIcon, "Start this tunnel", () => _ = StartTunnel(tunnel));
            var edit = Tool("", PencilIcon, "Edit", () => _ = EditTunnel(tunnel));
            var remove = Tool("", TrashIcon, "Delete", () => _ = DeleteTunnel(tunnel));
            foreach (var button in new[] { start, edit, remove }) { button.IsEnabled = !starting; buttons.Children.Add(button); }
        }

        var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, Fill = running ? Brushes.LimeGreen : starting ? Brushes.Orange : Brushes.Gray };
        var line = new DockPanel();
        DockPanel.SetDock(dot, Dock.Left);
        DockPanel.SetDock(buttons, Dock.Right);
        line.Children.Add(dot);
        line.Children.Add(buttons);
        line.Children.Add(words);
        return new Border { Child = line, Padding = new Thickness(14, 10), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.Parse("#262C38")), Background = new SolidColorBrush(Color.Parse("#151922")) };
    }

    private async Task StartTunnel(PortTunnel tunnel)
    {
        if (_vault is not { } vault || _tunnels.ContainsKey(tunnel.Id) || !_startingTunnels.Add(tunnel.Id)) return;
        _tunnelProblems.Remove(tunnel.Id);
        ShowTunnels();
        try
        {
            var host = vault.Data.Hosts.FirstOrDefault(h => h.Id == tunnel.HostId) ?? throw new InvalidOperationException("The host this tunnel goes through was deleted. Edit the tunnel and choose another one.");
            var credential = vault.Data.Credentials.FirstOrDefault(c => c.Id == host.CredentialId) ?? throw new InvalidOperationException($"{host.Name} has no credential.");
            var session = await TunnelSession.StartAsync(tunnel, host, credential, RouteFor(host), key => VerifyHostKey(host, key));
            if (!ReferenceEquals(vault, _vault)) { session.Dispose(); return; }
            _tunnels[tunnel.Id] = session;
            session.Lost += () => Dispatcher.UIThread.Post(() => TunnelLost(tunnel.Id, session));
            session.Problem += message => Dispatcher.UIThread.Post(() =>
            {
                if (!_tunnels.TryGetValue(tunnel.Id, out var current) || !ReferenceEquals(current, session)) return;
                _tunnelProblems[tunnel.Id] = $"Last problem: {message}";
                ShowTunnels();
            });
            if (!session.IsConnected) TunnelLost(tunnel.Id, session);
            else Note($"Tunnel \"{tunnel.Name}\" is running on localhost:{tunnel.LocalPort}.");
        }
        catch (Exception e)
        {
            if (!ReferenceEquals(vault, _vault)) return;
            _tunnelProblems[tunnel.Id] = e is HostKeyChangedException ? "The host key changed. Not connected." : e.Message;
            if (e is HostKeyChangedException) await Alert("WARNING: host key changed", e.Message);
        }
        finally { _startingTunnels.Remove(tunnel.Id); ShowTunnels(); }
    }

    private void TunnelLost(Guid id, TunnelSession session)
    {
        if (!_tunnels.TryGetValue(id, out var current) || !ReferenceEquals(current, session)) return;
        _tunnels.Remove(id);
        session.Dispose();
        _tunnelProblems[id] = "The connection was lost.";
        ShowTunnels();
    }

    private void StopTunnel(PortTunnel tunnel)
    {
        if (_tunnels.Remove(tunnel.Id, out var session)) session.Dispose();
        _tunnelProblems.Remove(tunnel.Id);
        ShowTunnels();
    }

    private void CloseTunnels()
    {
        foreach (var session in _tunnels.Values) session.Dispose();
        _tunnels.Clear(); _startingTunnels.Clear(); _tunnelProblems.Clear();
        _tunnelList.Children.Clear();
        _tunnelTab = null;
    }

    private void OpenThroughTunnel(PortTunnel tunnel)
    {
        try
        {
            var target = tunnel.OpenWith switch
            {
                "Remote Desktop" => new ProcessStartInfo("mstsc.exe", $"/v:127.0.0.1:{tunnel.LocalPort}"),
                "Browser (http)" => new ProcessStartInfo($"http://localhost:{tunnel.LocalPort}"),
                _ => new ProcessStartInfo($"https://localhost:{tunnel.LocalPort}")
            };
            target.UseShellExecute = true;
            using var process = Process.Start(target);
        }
        catch (Exception e) { Note("Could not open it: " + e.Message); }
    }

    private async Task DeleteTunnel(PortTunnel tunnel)
    {
        if (!await Confirm("Delete tunnel", $"Delete {tunnel.Name}?") || _vault is null) return;
        StopTunnel(tunnel);
        _vault.Data.Tunnels.Remove(tunnel);
        await SaveAsync();
        ShowTunnels();
    }

    private async Task EditTunnel(PortTunnel? tunnel)
    {
        if (_vault is null) return;
        var hosts = SftpHosts().Select(h => new SftpChoice(h, $"{h.Name} ({h.Address})")).ToList();
        if (hosts.Count == 0) { await Alert("No SSH hosts", "Add an SSH host with a credential first."); return; }
        var name = Box(tunnel?.Name ?? "", "Example: Switch web page");
        var through = new ComboBox { ItemsSource = hosts, SelectedItem = hosts.FirstOrDefault(h => h.Host?.Id == tunnel?.HostId) ?? hosts[0], MinWidth = 320 };
        var address = Box(tunnel?.Address ?? "", "192.168.1.20, or localhost for the server itself");
        var port = Box(tunnel?.Port.ToString() ?? "", "443");
        var local = Box(tunnel?.LocalPort.ToString() ?? "", "Leave blank to choose automatically");
        var open = new ComboBox { ItemsSource = OpenChoices, SelectedItem = tunnel?.OpenWith ?? "Browser (https)", MinWidth = 200 };
        string UsualPort() => (open.SelectedItem as string) switch { "Browser (https)" => "443", "Browser (http)" => "80", "Remote Desktop" => "3389", _ => "" };
        void ShowUsualPort() => port.PlaceholderText = UsualPort();
        open.SelectionChanged += (_, _) => ShowUsualPort();
        ShowUsualPort();
        string? CheckTunnel()
        {
            if (Uri.CheckHostName((address.Text ?? "").Trim()) == UriHostNameType.Unknown) return "Destination address must be only an IP address or host name, without https:// or a port.";
            if (string.IsNullOrWhiteSpace(port.Text) && UsualPort().Length == 0) return "Destination port is required when Open with is Nothing.";
            return PortProblem("Destination port", port.Text) ?? PortProblem("Local port", local.Text);
        }
        if (!await Form(tunnel is null ? "New tunnel" : "Edit tunnel", CheckTunnel, ("Name *", name), ("Go through", through), ("Destination address *", address),
                ("Destination port", port), ("Local port", local), ("Open with", open)) || _vault is null) return;

        if (string.IsNullOrWhiteSpace(port.Text)) port.Text = UsualPort();
        string target = (address.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name.Text)) { await Alert("Tunnel not saved", "Enter a name."); return; }
        if (Uri.CheckHostName(target) == UriHostNameType.Unknown) { await Alert("Tunnel not saved", "Enter only an IP address or host name, without https:// or a port."); return; }
        if (!int.TryParse(port.Text, out int remotePort) || remotePort is < 1 or > 65535) { await Alert("Tunnel not saved", "The destination port must be 1-65535."); return; }
        int localPort = remotePort < 1024 ? 8000 + remotePort : remotePort <= 55535 ? 10000 + remotePort : remotePort;
        if (!string.IsNullOrWhiteSpace(local.Text) && (!int.TryParse(local.Text, out localPort) || localPort is < 1 or > 65535)) { await Alert("Tunnel not saved", "The local port must be 1-65535, or blank."); return; }

        var item = tunnel ?? new PortTunnel();
        StopTunnel(item);
        item.Name = name.Text.Trim();
        item.HostId = (through.SelectedItem as SftpChoice)?.Host?.Id ?? item.HostId;
        item.Address = target;
        item.Port = remotePort;
        item.LocalPort = localPort;
        item.OpenWith = open.SelectedItem as string ?? "Nothing";
        if (tunnel is null) _vault.Data.Tunnels.Add(item);
        await SaveAsync();
        ShowTunnels();
    }
}
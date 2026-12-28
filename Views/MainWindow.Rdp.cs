using Avalonia.Controls;
using nssh.Models;

namespace nssh.Views;

// Remote Desktop tabs.
public partial class MainWindow
{
    private readonly List<RdpPane> _rdpPanes = new();

    private async Task StartRdp(SavedHost host)
    {
        if (_vault is null) return;
        if (!OperatingSystem.IsWindows()) { await Alert("Remote Desktop", "Remote Desktop needs Windows."); return; }
        if (string.IsNullOrWhiteSpace(host.Address)) { await Alert("No address", "Edit this host and enter its IP or FQDN."); return; }
        var credential = _vault.Data.Credentials.FirstOrDefault(c => c.Id == host.CredentialId);
        if (credential is null || credential.Password.Length == 0)
        { await Alert("No password", "Assign a credential with a username and password to this host first."); return; }

        var pane = new RdpPane(host, credential, Touch);
        pane.Tab = new TabItem { Header = TabHeader(host.Name + " (RDP)", () => CloseRdp(pane)), Tag = pane.View };
        pane.Finished += () => CloseRdp(pane);
        pane.Notice += Note;
        pane.Disconnected += () => { if (_vault?.Data.Hosts.Contains(host) == true) CheckHost(host); };
        _rdpPanes.Add(pane);
        _tabs.Add(pane.Tab);
        if (_tabControl is not null) _tabControl.SelectedItem = pane.Tab;
    }

    private Button? _rdpKeysButton;
    private RdpPane? ActiveRdp() => _rdpPanes.FirstOrDefault(r => ReferenceEquals(r.Tab, _tabControl?.SelectedItem));

    private void ShowRdpKeys()
    {
        if (_rdpKeysButton is null || ActiveRdp() is not { } pane) return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var (name, keys) in RdpPane.KeyMenu)
        {
            if (keys.Length == 0) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = new TextBlock { Text = name } };
            item.Click += (_, _) => pane.SendKeys(keys);
            menu.Items.Add(item);
        }
        menu.ShowAt(_rdpKeysButton);
    }

    private void CloseRdp(RdpPane pane)
    {
        if (!_rdpPanes.Remove(pane)) return;
        pane.Dispose();
        if (pane.Tab is not null) _tabs.Remove(pane.Tab);
    }
}
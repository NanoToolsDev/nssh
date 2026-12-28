using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO.Ports;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Renci.SshNet;
using nssh.Models;
using nssh.Security;
using nssh.Services;

namespace nssh.Views;

public partial class MainWindow : Window
{
    private readonly LocalSettings _settings = LocalSettings.Load();
    private VaultStore? _vault;
    private readonly Grid _root = new();
    private readonly TextBlock _message = Text("", 12);
    private readonly ObservableCollection<object> _hostItems = new();
    private readonly ObservableCollection<TabItem> _tabs = new();
    private readonly Dictionary<Guid, string> _states = new();
    private readonly List<TerminalPane> _terminals = new();
    private readonly List<SftpPane> _sftpPanes = new();
    private ListBox? _hostList;
    private TabControl? _tabControl;
    private TextBox? _search;
    private CancellationTokenSource? _monitorStop;
    private DateTime _activity = DateTime.UtcNow;
    private readonly DispatcherTimer _idleClock = new() { Interval = TimeSpan.FromSeconds(10) };

    private static TextBlock Text(string value, int size = 14) => new()
    { Text = value, FontSize = size, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private static Button Btn(string title, Action action)
    {
        const string plus = "M7,2H9V7H14V9H9V14H7V9H2V7H7Z";
        const string check = "M1,8L2.5,6.5L6,10L13.5,2.5L15,4L6,13Z";
        const string cross = "M3,1.5L8,6.5L13,1.5L14.5,3L9.5,8L14.5,13L13,14.5L8,9.5L3,14.5L1.5,13L6.5,8L1.5,3Z";
        const string pencil = "M2,11L11,2L14,5L5,14H2Z";
        const string trash = "M6,1H10V3H14V5H2V3H6ZM3,6H13L12,15H4Z";
        string icon = title switch
        {
            "Add" or "Add new" or "New credential" or "Create New Vault" or "Create Vault" => plus,
            "Rename" or "Edit selected" => pencil,
            "Delete" or "Delete selected" => trash,
            "Cancel" => cross,
            "Connect" => "M9,1L3,9H7L6,15L13,6H9Z",
            "Browse" => "M1,3H6L8,5H15V13H1Z",
            "Back" => "M7,2L8.5,3.5L5,7H15V9H5L8.5,12.5L7,14L1,8Z",
            "Unlock Vault" => "M4,7V5A4,4 0 0 1 12,5H10A2,2 0 0 0 6,5V7H13V15H3V7Z",
            _ => check
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new PathIcon { Data = Geometry.Parse(icon), Width = 12, Height = 12 });
        content.Children.Add(new TextBlock { Text = title == "Save / OK" ? "Save" : title, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, Margin = new Thickness(2), Padding = new Thickness(10, 5) };
        if (title is "Connect" or "Apply" or "Save / OK" or "Unlock Vault" or "Create Vault") button.Classes.Add("primary");
        if (title is "Delete" or "Delete selected") button.Foreground = new SolidColorBrush(Color.Parse("#FF7B72"));
        button.Click += (_, _) => action();
        return button;
    }
    private static StackPanel Row(params Control[] elements) => new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 }.AddChildren(elements);
    private static TextBox Box(string value = "", string watermark = "") => new() { Text = value, PlaceholderText = watermark, MinWidth = 180, Margin = new Thickness(2) };
    private static TextBox Secret(string value = "")
    {
        var box = new TextBox { Text = value, PasswordChar = '*', IsUndoEnabled = false, MinWidth = 180, Margin = new Thickness(2) };
        var eye = new ToggleButton
        {
            Content = new PathIcon { Data = Geometry.Parse("F0 M1,8C3,4 5.5,3 8,3S13,4 15,8C13,12 10.5,13 8,13S3,12 1,8ZM8,5.5A2.5,2.5 0 1 0 8,10.5A2.5,2.5 0 1 0 8,5.5Z"), Width = 14, Height = 14 },
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2),
            Focusable = false
        };
        ToolTip.SetTip(eye, "Show or hide password");
        eye.IsCheckedChanged += (_, _) => box.RevealPassword = eye.IsChecked == true;
        box.InnerRightContent = eye;
        return box;
    }
    private void Note(string message) => _message.Text = message;
    private void DetachMessage()
    {
        if (_message.Parent is Panel panel) panel.Children.Remove(_message);
    }

    public MainWindow()
    {
        InitializeComponent();
        Content = _root;
        RememberWindowSize();
        TerminalPane.FontSize = Math.Clamp(_settings.TerminalFontSize, 8, 32);
        // Open smaller when the default size does not fit the screen.
        if (Screens.Primary is { } screen)
        {
            Width = Math.Min(Width, screen.WorkingArea.Width / screen.Scaling * 0.95);
            Height = Math.Min(Height, screen.WorkingArea.Height / screen.Scaling * 0.92);
        }
        PointerPressed += (_, _) => Touch();
        KeyDown += (_, _) => Touch();
        _idleClock.Tick += (_, _) =>
        {
            int mins = _vault?.Data.Options.AutoLockMinutes ?? 0;
            if (mins > 0 && DateTime.UtcNow - _activity > TimeSpan.FromMinutes(mins)) Lock();
        };
        _idleClock.Start();
        Activated += (_, _) => OnReturnToWindow();
        AddHandler(PointerMovedEvent, (_, _) => OnReturnToWindow(), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        _network.Changed += () => Dispatcher.UIThread.Post(OnNetworkChanged);
        _lockWatcher.Locked += () => Dispatcher.UIThread.Post(() => { if (_vault?.Data.Options.LockWithWindows == true) Lock(); });
        _tabs.CollectionChanged += (_, _) => SyncPages();
        Closed += (_, _) => { _network.Dispose(); _lockWatcher.Dispose(); CloseVault(); };
        Opened += async (_, _) => await AutoUnlockAsync();
        if (RememberedPassword.TryGet(_settings.LastPath) is null) ShowUnlock();
        else ShowDecrypting();
    }

    private readonly SystemLockWatcher _lockWatcher = new();
    private readonly NetworkWatcher _network = new();
    private CancellationTokenSource? _networkCheck;

    // Each new change starts the wait again. Unreachable hosts get a few more tries, because a VPN can take a while.
    private async void OnNetworkChanged()
    {
        _networkCheck?.Cancel();
        var stop = _networkCheck = new CancellationTokenSource();
        try
        {
            await Task.Delay(2000, stop.Token);
            if (_vault is null) return;
            if (!TracksHosts) return;
            Note("Network changed, checking hosts...");
            CheckAll();
            foreach (int wait in new[] { 6000, 12000, 20000 })
            {
                await Task.Delay(wait, stop.Token);
                if (_vault is null) return;
                foreach (var host in _vault.Data.Hosts.Where(h => _states.GetValueOrDefault(h.Id) == "Offline").ToArray()) CheckHost(host);
            }
        }
        catch (OperationCanceledException) { }
    }

    private DateTime _lastSeen = DateTime.UtcNow;

    // Some VPNs change nothing Windows reports, so check once when the user comes back to the window.
    private void OnReturnToWindow()
    {
        var now = DateTime.UtcNow;
        bool returned = now - _lastSeen > TimeSpan.FromSeconds(4);
        _lastSeen = now;
        if (returned) CheckAll();
    }

    private void RememberWindowSize()
    {
        if (_settings.WindowWidth > 0 && _settings.WindowHeight > 0)
        {
            Width = Math.Max(MinWidth, _settings.WindowWidth);
            Height = Math.Max(MinHeight, _settings.WindowHeight);
        }
        if (_settings.WindowMaximized) WindowState = WindowState.Maximized;

        PropertyChanged += (_, e) =>
        {
            if (e.Property != ClientSizeProperty) return;
            // Wait a moment, so a maximized size is not mistaken for the normal one.
            Dispatcher.UIThread.Post(() =>
            {
                if (WindowState != WindowState.Normal || ClientSize.Width < 1) return;
                _settings.WindowWidth = ClientSize.Width;
                _settings.WindowHeight = ClientSize.Height;
            }, DispatcherPriority.Background);
        };
        Closing += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) _settings.WindowMaximized = WindowState == WindowState.Maximized;
            try { _settings.Save(); } catch (Exception e) { Debug.WriteLine("Could not save the window size: " + e.Message); }
        };
    }

    private void Touch() => _activity = DateTime.UtcNow;
    private void ShowUnlock()
    {
        _root.Children.Clear();
        DetachMessage();

        var path = Box(_settings.LastPath, "Path to vault");
        var password = Secret();
        password.PlaceholderText = "Vault password";
        var remember = new CheckBox
        {
            Content = "Unlock automatically on this PC",
            FontSize = 12,
            IsChecked = RememberedPassword.TryGet(_settings.LastPath) is not null
        };
        async void Submit()
        {
            await UnlockFromScreenAsync(path.Text ?? "", password.Text ?? "", remember.IsChecked == true);
            if (_vault is not null) password.Text = "";
        }
        password.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Submit(); } };
        password.AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() => password.Focus());

        var browse = Btn("Browse", () => _ = BrowseVault(path));
        var pathRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        pathRow.Children.Add(browse);
        pathRow.Children.Add(path);

        var unlockButton = Btn("Unlock Vault", Submit);
        unlockButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        unlockButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        unlockButton.Padding = new Thickness(10, 8);

        var create = Btn("Create New Vault", ShowCreateVault);
        create.Classes.Add("flat");
        create.HorizontalAlignment = HorizontalAlignment.Center;

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new Image
        {
            Source = new Avalonia.Media.Imaging.Bitmap(AssetLoader.Open(new Uri("avares://nssh/Assets/nssh.ico"))),
            Width = 72,
            Height = 72,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(new TextBlock { Text = "nssh", FontSize = 26, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = "Unlock your encrypted vault", FontSize = 12.5, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -6, 0, 12) });
        panel.Children.Add(pathRow);
        panel.Children.Add(password);
        panel.Children.Add(remember);
        panel.Children.Add(unlockButton);
        panel.Children.Add(new Separator { Margin = new Thickness(0, 6) });
        panel.Children.Add(create);
        panel.Children.Add(_message);

        _root.Children.Add(new Border
        {
            Child = panel,
            Width = 420,
            Padding = new Thickness(32),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.Parse("#262C38")),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        });
        Note("");
    }

    private async Task UnlockFromScreenAsync(string path, string password, bool remember)
    {
        _root.IsEnabled = false;
        try
        {
            await UnlockAsync(path, password, false);
            if (_vault is null) return;
            if (remember && password.Length > 0) RememberedPassword.Save(_vault.PathName, password);
            else RememberedPassword.Clear();
        }
        catch (Exception e) { Note("Could not update automatic unlock: " + e.Message); }
        finally { _root.IsEnabled = true; }
    }

    private void ShowDecrypting()
    {
        _root.Children.Clear();
        DetachMessage();

        var panel = new StackPanel
        {
            Width = 300,
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(new Image
        {
            Source = new Avalonia.Media.Imaging.Bitmap(AssetLoader.Open(new Uri("avares://nssh/Assets/nssh.ico"))),
            Width = 72,
            Height = 72,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(new TextBlock { Text = "nssh", FontSize = 26, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        _message.HorizontalAlignment = HorizontalAlignment.Center;
        panel.Children.Add(_message);
        _root.Children.Add(panel);
        Note("Decrypting vault...");
    }

    private async Task AutoUnlockAsync()
    {
        string path = _settings.LastPath;
        string? password = RememberedPassword.TryGet(path);
        if (password is null || _vault is not null) return;
        await UnlockAsync(path, password, false);
        _message.HorizontalAlignment = HorizontalAlignment.Stretch;
        if (_vault is not null) return;

        // Automatic unlock failed: fall back to the password screen and keep the reason visible.
        string error = _message.Text ?? "Automatic unlock failed.";
        ShowUnlock();
        Note(error);
    }

    private void ShowCreateVault()
{
    _root.Children.Clear();
    DetachMessage();

    string initialDirectory = Environment.GetFolderPath(
        Environment.SpecialFolder.MyDocuments
    );

    if (!string.IsNullOrWhiteSpace(_settings.LastPath))
    {
        string? previousDirectory = Path.GetDirectoryName(
            _settings.LastPath
        );

        if (!string.IsNullOrWhiteSpace(previousDirectory) &&
            Directory.Exists(previousDirectory))
        {
            initialDirectory = previousDirectory;
        }
    }

    var name = Box("", "MyVault");
    name.MinWidth = 420;

    var directory = Box(initialDirectory, "Select vault directory");
    directory.MinWidth = 420;

    var password = Secret();
    password.MinWidth = 420;

    var confirmPassword = Secret();
    confirmPassword.MinWidth = 420;

    var panel = new StackPanel
    {
        Spacing = 12,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        MaxWidth = 700
    };

    panel.Children.Add(Text("Create New Vault", 27));

    panel.Children.Add(Text("Vault name"));
    panel.Children.Add(name);

    panel.Children.Add(Text("Save location"));

    panel.Children.Add(Row(
        directory,
        Btn("Browse", async () =>
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = "Choose vault location",
                    AllowMultiple = false
                }
            );

            if (folders.Count > 0)
            {
                string? selected = folders[0].TryGetLocalPath();

                if (!string.IsNullOrWhiteSpace(selected))
                    directory.Text = selected;
            }
        })
    ));

    panel.Children.Add(Text("Password"));
    panel.Children.Add(password);

    panel.Children.Add(Text("Confirm password"));
    panel.Children.Add(confirmPassword);
    var lockWithWindows = new CheckBox { Content = "Lock when Windows locks or sleeps (closes open sessions)", IsChecked = true };
    panel.Children.Add(lockWithWindows);

    

    panel.Children.Add(Row(
        Btn("Create Vault", () =>
            _ = CreateVaultFromScreenAsync(
                name.Text ?? "",
                directory.Text ?? "",
                password.Text ?? "",
                confirmPassword.Text ?? "", lockWithWindows.IsChecked == true
            )
        ),
        Btn("Back", ShowUnlock)
    ));

    panel.Children.Add(_message);

    _root.Children.Add(panel);

    Note("Choose a name and location for your new vault.");
}

private async Task CreateVaultFromScreenAsync(
    string name,
    string directory,
    string password,
    string confirmation,
    bool lockWithWindows)
{
    try
    {
        name = name.Trim();
        directory = directory.Trim();

        if (string.IsNullOrWhiteSpace(name))
        {
            Note("Enter a vault name.");
            return;
        }

        if (name != Path.GetFileName(name) ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name is "." or "..")
        {
            Note("Enter a valid filename without directory separators.");
            return;
        }

        if (string.IsNullOrWhiteSpace(directory) ||
            !Directory.Exists(directory))
        {
            Note("Select an existing directory.");
            return;
        }

        if (string.IsNullOrEmpty(password))
        {
            Note("Enter a password. It is required.");
            return;
        }

        if (password != confirmation)
        {
            Note("Passwords do not match.");
            return;
        }

        if (!name.EndsWith(".nssh", StringComparison.OrdinalIgnoreCase))
        {
            name += ".nssh";
        }

        string fullPath = Path.GetFullPath(
            Path.Combine(directory, name)
        );

        if (File.Exists(fullPath))
        {
            Note("A vault with this name already exists.");
            return;
        }

        await UnlockAsync(fullPath, password, true);
        if (!lockWithWindows && _vault is not null) { _vault.Data.Options.LockWithWindows = false; await SaveAsync(); }
    }
    catch (Exception ex)
    {
        Note("Vault creation error: " + ex.Message);
    }
}
private async Task BrowseVault(TextBox path)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open vault",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Vaults") { Patterns = new[] { "*.nssh" } } }
        });
        if (files.Count > 0) path.Text = files[0].TryGetLocalPath() ?? "";
    }

    private async Task UnlockAsync(string path, string password, bool create)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) { Note("Enter a vault path first."); return; } if (!path.EndsWith(".nssh", StringComparison.OrdinalIgnoreCase)) { Note("Choose a .nssh vault file."); return; }
            if (string.IsNullOrEmpty(password)) { Note("Enter your vault password."); return; }
            Note(create ? "Creating vault, this can take a few seconds..." : "Decrypting vault...");
            _vault = create ? await VaultStore.CreateAsync(path, password) : await VaultStore.OpenAsync(path, password);
            _settings.LastPath = Path.GetFullPath(path); _settings.Save();
            Touch(); await AddDefaultSnippets(); ShowDashboard(); CheckAll();
        }
        catch (System.Security.Cryptography.CryptographicException) { Note("Wrong password."); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { Note("Vault file not found. Check the path."); }
        catch (Exception e) { Note("Vault error: " + e.Message); }
    }

    private async Task SaveAsync()
    {
        try { if (_vault is not null) await _vault.SaveAsync(); }
        catch (Exception e) { Note("Save failed: " + e.Message); await Alert("Vault save failed", e.Message); }
    }

    private void CloseVault()
    {
        _monitorStop?.Cancel(); _monitorStop?.Dispose(); _monitorStop = null;
        foreach (var rdp in _rdpPanes.ToArray()) rdp.Dispose();
        _rdpPanes.Clear();
        foreach (var terminal in _terminals.ToArray()) terminal.Dispose();
        _terminals.Clear(); _tabs.Clear();
        foreach (var pane in _sftpPanes.ToArray()) pane.Dispose();
        _sftpPanes.Clear();
        CloseTunnels();
        _vault?.Dispose(); _vault = null; _states.Clear();
        _liveSessions.Clear(); _hostItems.Clear();
        if (_tabControl is not null) _tabControl.ItemsSource = null;
        if (_hostList is not null) _hostList.ItemsSource = null;
        _tabControl = null; _hostList = null; _search = null;
    }
    private void Lock()
    {
        if (_vault is null) return;
        foreach (var window in OwnedWindows.ToArray())
        {
            foreach (var box in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window).OfType<TextBox>().ToArray()) box.Text = "";
            window.Close();
        }
        CloseVault();
        ShowUnlock();
        Note("Vault locked. Running sessions were closed.");
        _ = Task.Run(() => FreeMemory());
    }

    private static async Task FreeMemory()
    {
        await Task.Delay(2000); // Sessions need a moment to close.
        for (int i = 0; i < 2; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            GC.WaitForPendingFinalizers();
        }
    }

    private static Button Tool(string label, string icon, string tip, Action action, string style = "flat")
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new PathIcon { Data = Geometry.Parse(icon), Width = 13, Height = 13 });
        if (label.Length > 0) content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, Padding = new Thickness(9, 5) };
        button.Classes.Add(style);
        ToolTip.SetTip(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private static Control TabHeader(string title, Action close)
    {
        string shape = title.EndsWith("SFTP")
            ? "M1,3H6L8,5H15V13H1Z"
            : title.EndsWith("(RDP)") ? "M1,2H15V11H9V13H11V14H5V13H7V11H1ZM3,4V9H13V4Z"
            : "M1,3L2.5,1.8L8,8L2.5,14.2L1,13L5.5,8ZM8,12H15V14H8Z";
        var icon = new PathIcon { Data = Geometry.Parse(shape), Width = 13, Height = 13, Opacity = 0.8 };
        var label = new TextBlock { Text = title, FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center };
        var button = new Button
        {
            Content = new PathIcon { Data = Geometry.Parse("M3,1.5L8,6.5L13,1.5L14.5,3L9.5,8L14.5,13L13,14.5L8,9.5L3,14.5L1.5,13L6.5,8L1.5,3Z"), Width = 9, Height = 9 },
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(6, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Focusable = false
        };
        button.Classes.Add("flat");
        ToolTip.SetTip(button, "Close tab");
        button.Click += (_, _) => close();
        var row = Row(icon, label, button);
        row.Spacing = 8;
        return row;
    }

    private static MenuItem MenuEntry(string title, Action action)
    {
        var entry = new MenuItem { Header = title };
        entry.Click += (_, _) => action();
        return entry;
    }

    private void ShowDashboard()
    {
        if (_vault is null) return;
        _root.Children.Clear();
        DetachMessage();
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };

        var left = Row(
            new TextBlock { Text = "nssh", FontSize = 16, FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center },
            Tool("New host", "M7,2H9V7H14V9H9V14H7V9H2V7H7Z", "Add a saved host", () => _ = EditHost(), "primary"),
            Tool("SFTP", "M1,3H6L8,5H15V13H1Z", "File transfer", () => _ = OpenSftp()),
            Tool("Quick SSH", "M9,1L3,9H7L6,15L13,6H9Z", "Connect without saving", () => _ = QuickConnect()),
            Tool("Local", "M1,3L2.5,1.8L8,8L2.5,14.2L1,13L5.5,8ZM8,12H15V14H8Z", "Local PowerShell", () => _ = StartTerminal(new WindowsPtySession(), "Local PowerShell")),
            Tool("Groups", "M1,2H7V7H1ZM9,2H15V7H9ZM1,9H7V14H1ZM9,9H15V14H9Z", "Manage groups", () => _ = ManageGroups()),
            Tool("Credentials", "M5,4A4,4 0 1 0 5,12A4,4 0 0 0 8.7,9.5H11V12H13V9.5H15V6.5H8.7A4,4 0 0 0 5,4Z", "Credential profiles", () => _ = EditCredentials()),
            SnippetsButton(),
            TunnelsButton());

        var end = Row(
            Tool("", "M19.14,12.94c0.04-0.3,0.06-0.61,0.06-0.94c0-0.32-0.02-0.64-0.07-0.94l2.03-1.58c0.18-0.14,0.23-0.41,0.12-0.61l-1.92-3.32c-0.12-0.22-0.37-0.29-0.59-0.22l-2.39,0.96c-0.5-0.38-1.03-0.7-1.62-0.94L14.4,2.81c-0.04-0.24-0.24-0.41-0.48-0.41h-3.84c-0.24,0-0.43,0.17-0.47,0.41L9.25,5.35C8.66,5.59,8.12,5.92,7.63,6.29L5.24,5.33c-0.22-0.08-0.47,0-0.59,0.22L2.74,8.87C2.62,9.08,2.66,9.34,2.86,9.48l2.03,1.58C4.84,11.36,4.8,11.69,4.8,12s0.02,0.64,0.07,0.94l-2.03,1.58c-0.18,0.14-0.23,0.41-0.12,0.61l1.92,3.32c0.12,0.22,0.37,0.29,0.59,0.22l2.39-0.96c0.5,0.38,1.03,0.7,1.62,0.94l0.36,2.54c0.05,0.24,0.24,0.41,0.48,0.41h3.84c0.24,0,0.44-0.17,0.47-0.41l0.36-2.54c0.59-0.24,1.13-0.56,1.62-0.94l2.39,0.96c0.22,0.08,0.47,0,0.59-0.22l1.92-3.32c0.12-0.22,0.07-0.47-0.12-0.61L19.14,12.94z M12,15.6c-1.98,0-3.6-1.62-3.6-3.6s1.62-3.6,3.6-3.6s3.6,1.62,3.6,3.6S13.98,15.6,12,15.6z", "Settings", () => _ = SettingsDialog()),
            Tool("", "M5,4A4,4 0 1 0 5,12A4,4 0 0 0 8.7,9.5H11V12H13V9.5H15V6.5H8.7A4,4 0 0 0 5,4Z", "Change vault password", () => _ = ChangeMasterPassword()),
            Tool("", "M8,1L14,3V8C14,12 11,14 8,15C5,14 2,12 2,8V3Z", "Restart as administrator", () => _ = RestartElevated()),
            Tool("", "M4,7V5A4,4 0 0 1 12,5V7H13V15H3V7ZM6,7H10V5A2,2 0 0 0 6,5Z", "Lock vault", Lock));

        var bar = new DockPanel { Margin = new Thickness(6, 4) };
        DockPanel.SetDock(end, Dock.Right);
        bar.Children.Add(end);
        bar.Children.Add(left);
        layout.Children.Add(new Border { Child = bar, BorderBrush = new SolidColorBrush(Color.Parse("#262C38")), BorderThickness = new Thickness(0, 0, 0, 1) });

        var area = new Grid { ColumnDefinitions = new ColumnDefinitions("250,*") };
        Grid.SetRow(area, 1); layout.Children.Add(area);

        var sidebar = new DockPanel { Margin = new Thickness(8) };
        _search = Box("", "Search hosts..."); _search.TextChanged += (_, _) => RefreshHosts();
        DockPanel.SetDock(_search, Dock.Top); sidebar.Children.Add(_search);
        _hostList = new ListBox { ItemsSource = _hostItems, Margin = new Thickness(0, 6), Background = Brushes.Transparent };
        _hostList.ItemTemplate = new FuncDataTemplate<object>((entry, _) =>
        {
            if (entry is GroupHeader header) return GroupRow(header);
            if (entry is not HostItem item) return new TextBlock();
            var row = new DockPanel();
            var dot = new Avalonia.Controls.Shapes.Ellipse { IsVisible = TracksHosts, Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
            dot.Bind(Avalonia.Controls.Shapes.Ellipse.FillProperty, new Binding(nameof(HostItem.StatusBrush)));
            string detail = item.Host.Method == "Serial"
                ? $"{item.Host.SerialPort} @ {item.Host.BaudRate}"
                : $"{item.Host.Method}  {item.Host.Address}:{item.Host.Port}" + (JumpHostOf(item.Host) is { } gate ? "  via " + gate.Name : "");
            var words = new StackPanel { Margin = new Thickness(9, 0, 0, 0) }; ToolTip.SetTip(words, detail);
            words.Children.Add(new TextBlock { Text = item.Host.Name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
            words.Children.Add(new TextBlock { Text = detail, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = new SolidColorBrush(Color.Parse("#8B95A7")) });
            row.Children.Add(dot);
            row.Children.Add(words);
            row.Margin = new Thickness(item.Indent, 0, 0, 0);
            var line = new DockPanel();
            var badge = OsBadge(item.Host.DeviceType ?? item.Host.DetectedOs);
            if (badge is not null) { badge.Margin = new Thickness(8, 0, 0, 0); DockPanel.SetDock(badge, Dock.Right); line.Children.Add(badge); }
            line.Children.Add(row);
            return line;
        });

        var menu = new ContextMenu();
        menu.Items.Add(MenuEntry("Connect", () => _ = TryConnect()));
        menu.Items.Add(MenuEntry("Edit", () => _ = EditSelected()));
        menu.Items.Add(MenuEntry("Duplicate", () => _ = DuplicateSelected()));
        menu.Items.Add(MenuEntry("Toggle favorite", () => _ = ToggleFavorite()));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("Delete", () => _ = DeleteSelected()));
        _hostList.ContextMenu = menu;
        _hostList.Styles.Add(new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<ListBoxItem>(x))
        {
            Setters = { new Avalonia.Styling.Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch) }
        });
        _hostList.DoubleTapped += (_, _) => _ = TryConnect();
        _hostList.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) _ = TryConnect();
            else if (e.Key == Key.Delete) _ = DeleteSelected();
        };
        sidebar.Children.Add(_hostList);
        area.Children.Add(sidebar);

        _tabControl = new TabControl { ItemsSource = _tabs, Padding = new Thickness(0) };
        _pages = new Panel { Background = new SolidColorBrush(Color.Parse("#101218")) };
        _tabControl.SelectionChanged += (_, _) =>
        {
            SyncPages();
            if (_tabControl?.SelectedItem is TabItem selected)
            {
                _rdpPanes.FirstOrDefault(r => ReferenceEquals(r.Tab, selected))?.Focus();
                var terminal = _terminals.FirstOrDefault(t => ReferenceEquals(t.Tab, selected));
                if (terminal is not null)
                    Dispatcher.UIThread.Post(() => { terminal.Refresh(); terminal.Focus(); }, DispatcherPriority.Background);
            }
        };
        var sessions = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(_pages, 1);
        sessions.Children.Add(_tabControl);
        sessions.Children.Add(_pages);
        _emptyTitle = new TextBlock { FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = new SolidColorBrush(Color.Parse("#E6EDF3")), HorizontalAlignment = HorizontalAlignment.Center };
        _emptyText = new TextBlock { FontSize = 13, LineHeight = 21, Foreground = new SolidColorBrush(Color.Parse("#8B95A7")), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center };
        _empty = new StackPanel { Spacing = 10, MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _empty.Children.Add(new Image { Source = new Avalonia.Media.Imaging.Bitmap(AssetLoader.Open(new Uri("avares://nssh/Assets/nssh.ico"))), Width = 72, Height = 72, Margin = new Thickness(0, 0, 0, 6), HorizontalAlignment = HorizontalAlignment.Center });
        _empty.Children.Add(_emptyTitle);
        _empty.Children.Add(_emptyText);
        Grid.SetRow(_empty, 1);
        sessions.Children.Add(_empty);
        _tabControl.Margin = new Thickness(0, 0, 88, 0);
        _passwordButton = Tool("", "M0,0H1V1H0Z", "Send saved password to a password prompt", () => ActivePane()?.PastePassword?.Invoke());
        _passwordButton.Content = new TextBlock { Text = "***", FontSize = 16, FontWeight = FontWeight.Bold };
        _passwordButton.Focusable = false;
        _passwordButton.IsVisible = false;
        _passwordButton.HorizontalAlignment = HorizontalAlignment.Right;
        _passwordButton.VerticalAlignment = VerticalAlignment.Center;
        _passwordButton.Margin = new Thickness(0, 0, 8, 0);
        _snippetButton = Tool("", "M0,0H1V1H0Z", "Run a snippet", ShowSnippetMenu);
        _snippetButton.Content = new TextBlock { Text = "{}", FontSize = 15, FontWeight = FontWeight.Bold };
        _snippetButton.Focusable = false;
        _snippetButton.IsVisible = false;
        _snippetButton.VerticalAlignment = VerticalAlignment.Center;
        var tabButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        tabButtons.Children.Add(_snippetButton);
        tabButtons.Children.Add(_passwordButton);
        _rdpKeysButton = Tool("", "M1,3H15V13H1ZM3,5V7H5V5ZM6,5V7H8V5ZM9,5V7H11V5ZM12,5V7H13V5ZM4,9V11H12V9Z", "Send keys to Remote Desktop", ShowRdpKeys);
        _rdpKeysButton.Focusable = false;
        _rdpKeysButton.IsVisible = false;
        _rdpKeysButton.VerticalAlignment = VerticalAlignment.Center;
        _rdpKeysButton.Margin = new Thickness(0, 0, 8, 0);
        tabButtons.Children.Add(_rdpKeysButton);
        sessions.Children.Add(tabButtons);
        Grid.SetColumn(sessions, 1); area.Children.Add(sessions);

        _message.Margin = new Thickness(10, 3);
        _message.FontSize = 11;
        var status = new Panel();
        status.Children.Add(_message);
        var footer = new Border { Child = status, Background = new SolidColorBrush(Color.Parse("#151922")) };
        Grid.SetRow(footer, 2); layout.Children.Add(footer);

        _root.Children.Add(layout);
        Note($"Vault: {_vault.PathName}");
        RefreshHosts();
    }

    private Panel _pages = new();
    private Button? _passwordButton;
    private TerminalPane? ActivePane() => _terminals.FirstOrDefault(t => ReferenceEquals(t.Tab, _tabControl?.SelectedItem));

    private StackPanel? _empty;
    private TextBlock? _emptyTitle;
    private TextBlock? _emptyText;

    private void UpdateEmpty()
    {
        if (_empty is null || _emptyTitle is null || _emptyText is null) return;
        bool hasHosts = _vault?.Data.Hosts.Count > 0;
        _emptyTitle.Text = hasHosts ? "Connect to a host" : "Add your first host";
        _emptyText.Text = hasHosts
            ? "Double-click a host on the left to open a terminal.\nRight-click it to edit, duplicate or delete it." + (TracksHosts ? "\n\nGreen dot: reachable. Red dot: not reachable." : "")
            : "Select New host to save an SSH server or serial console.\n\nUse Quick SSH to connect once without saving,\nor Local to open PowerShell on this PC.";
        _empty.IsVisible = _tabs.Count == 0;
    }

    private void SyncPages()
    {
        if (_snippetButton is not null) _snippetButton.IsVisible = ActivePane()?.Host is not null;
        if (_rdpKeysButton is not null) _rdpKeysButton.IsVisible = ActiveRdp() is not null; if (_passwordButton is not null) _passwordButton.IsVisible = ActivePane()?.PastePassword is not null;
        var views = _tabs.Select(t => t.Tag).OfType<Control>().ToList();
        foreach (var old in _pages.Children.Where(c => !views.Contains(c)).ToList()) _pages.Children.Remove(old);
        UpdateEmpty();
        var current = (_tabControl?.SelectedItem as TabItem)?.Tag;
        foreach (var view in views)
        {
            view.IsVisible = ReferenceEquals(view, current);
            if (!_pages.Children.Contains(view)) _pages.Children.Add(view);
        }
    }

    // Your own icon first, then the one built into nssh.
    private static string? ReadOsIcon(string file, string os)
    {
        try
        {
            if (File.Exists(file)) return File.ReadAllText(file);
            var builtIn = new Uri($"avares://nssh/Assets/os-icons/{os}.svg");
            if (!AssetLoader.Exists(builtIn)) return null;
            using var reader = new StreamReader(AssetLoader.Open(builtIn));
            return reader.ReadToEnd();
        }
        catch (Exception e) { Debug.WriteLine("OS icon failed: " + e.Message); return null; }
    }

    private static Control? OsBadge(string? os)
    {
        if (string.IsNullOrEmpty(os)) return null;
        string custom = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "nssh", "os-icons", os + ".png");
        if (File.Exists(custom))
        {
            try { return new Image { Source = new Avalonia.Media.Imaging.Bitmap(custom), Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Center }; }
            catch { }
        }
        var (label, color) = DeviceTypes.Badge(os);
        string svgFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "nssh", "os-icons", os + ".svg");
        if (ReadOsIcon(svgFile, os) is { } svg)
        {
            try
            {
                var paths = System.Text.RegularExpressions.Regex.Matches(svg, "\\sd=\"([^\"]+)\"");
                string data = string.Join(" ", paths.Select(m => m.Groups[1].Value));
                string tileColor = os switch { "debian" => "#D70A53", "ubuntu" => "#E95420", "windows" => "#00A1F1", _ => color };
                var tile = new Border
                {
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(7),
                    Background = new SolidColorBrush(Color.Parse(tileColor)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new PathIcon { Data = Geometry.Parse("F1 " + data), Width = 19, Height = 19, Foreground = Brushes.White }
                };
                ToolTip.SetTip(tile, os);
                return tile;
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("OS icon failed: " + ex.Message); }
        }
        var badge = new Border
        {
            Background = new SolidColorBrush(Color.Parse(color)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Brushes.White }
        };
        ToolTip.SetTip(badge, os);
        return badge;
    }

    private HostItem? Selected => _hostList?.SelectedItem as HostItem;
    private readonly HashSet<Guid> _collapsed = new();

    private Control GroupRow(GroupHeader group)
    {
        var muted = new SolidColorBrush(Color.Parse("#8B95A7"));
        var row = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(12 * group.Depth, 0, 0, 0) };
        var arrow = new PathIcon { Data = Geometry.Parse(group.Collapsed ? "M5,2L11,8L5,14Z" : "M2,5L14,5L8,11Z"), Width = 8, Height = 8, Foreground = muted, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var count = new TextBlock { Text = group.Count.ToString(), FontSize = 11, Foreground = muted, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(arrow, Dock.Left);
        DockPanel.SetDock(count, Dock.Right);
        row.Children.Add(arrow);
        row.Children.Add(count);
        row.Children.Add(new TextBlock { Text = group.Name, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        row.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            Touch();
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            if (!_collapsed.Remove(group.Id)) _collapsed.Add(group.Id);
            Dispatcher.UIThread.Post(RefreshHosts);
        };
        // The host menu must not open from a group row.
        row.ContextRequested += (_, e) => e.Handled = true;
        return row;
    }

    private bool SearchMatches(SavedHost host, string search)
    {
        bool Has(string value) => value.Contains(search, StringComparison.OrdinalIgnoreCase);
        if (Has(host.Name) || Has(host.Address)) return true;
        if (search.Length < 2) return false; // One letter would match almost every group name.
        return host.GroupId is not null && Has(GroupPath(host.GroupId)) || host.Method == "Serial" && Has("Serial " + host.SerialPort);
    }

    private void RefreshHosts()
    {
        if (_vault is null) return;
        Guid? previouslySelected = Selected?.Host.Id;
        var scroll = _hostList?.Scroll;
        var offset = scroll?.Offset ?? default;
        UpdateEmpty();
        string search = _search?.Text?.Trim() ?? "";
        var groups = _vault.Data.Groups;
        var matches = _vault.Data.Hosts
            .Where(h => search.Length == 0 || SearchMatches(h, search))
            .OrderByDescending(h => h.Favorite).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var visited = new HashSet<Guid>();
        _hostItems.Clear();

        void AddHosts(IEnumerable<SavedHost> hosts, int indent)
        {
            foreach (var host in hosts)
                _hostItems.Add(new HostItem
                {
                    Host = host,
                    Display = $"{host.Name} [{host.Method}]\n{host.Address}:{host.Port}",
                    State = _states.GetValueOrDefault(host.Id, "Unknown"),
                    Indent = indent
                });
        }

        int CountHosts(Guid id, HashSet<Guid> seen) => !seen.Add(id) ? 0
            : matches.Count(h => h.GroupId == id) + groups.Where(g => g.ParentId == id).Sum(g => CountHosts(g.Id, seen));

        void AddGroup(HostGroup group, int depth, bool hidden)
        {
            if (!visited.Add(group.Id)) return;
            int count = CountHosts(group.Id, new HashSet<Guid>());
            bool collapsed = search.Length == 0 && _collapsed.Contains(group.Id);
            if (!hidden && (search.Length == 0 || count > 0)) _hostItems.Add(new GroupHeader(group.Id, group.Name, count, depth, collapsed));
            hidden |= collapsed;
            if (!hidden) AddHosts(matches.Where(h => h.GroupId == group.Id), 10 + 12 * depth);
            foreach (var child in groups.Where(g => g.ParentId == group.Id).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
                AddGroup(child, depth + 1, hidden);
        }

        foreach (var group in groups.Where(g => g.ParentId is null || groups.All(p => p.Id != g.ParentId)).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
            AddGroup(group, 0, false);

        // Hosts without a group always go last.
        var ungrouped = matches.Where(h => h.GroupId is not Guid id || !visited.Contains(id)).ToList();
        if (groups.Count == 0) AddHosts(ungrouped, 0);
        else if (ungrouped.Count > 0)
        {
            bool collapsed = search.Length == 0 && _collapsed.Contains(Guid.Empty);
            _hostItems.Add(new GroupHeader(Guid.Empty, "Ungrouped", ungrouped.Count, 0, collapsed));
            if (!collapsed) AddHosts(ungrouped, 10);
        }

        if (previouslySelected is not null && _hostList is not null)
            _hostList.SelectedItem = _hostItems.OfType<HostItem>().FirstOrDefault(x => x.Host.Id == previouslySelected);
        if (scroll is not null) Dispatcher.UIThread.Post(() => scroll.Offset = offset, DispatcherPriority.Loaded);
    }
    private string GroupPath(Guid? id)
    {
        if (_vault is null || id is null) return "Ungrouped";
        var names = new List<string>(); var visited = new HashSet<Guid>();
        while (id is Guid current && visited.Add(current))
        {
            var group = _vault.Data.Groups.FirstOrDefault(g => g.Id == current);
            if (group is null) break;
            names.Insert(0, group.Name); id = group.ParentId;
        }
        return string.Join(" / ", names);
    }

    private async Task EditGroup()
    {
        if (_vault is null) return;
        var name = Box("", "Group name");
        var parents = new List<GroupChoice> { new(null, "Top level") };
        parents.AddRange(_vault.Data.Groups.Select(g => new GroupChoice(g.Id, GroupPath(g.Id))));
        var parent = new ComboBox { ItemsSource = parents, SelectedIndex = 0, MinWidth = 300 };
        if (await Form("Add group", ("Name *", name), ("Parent group", parent)))
        {
            if (string.IsNullOrWhiteSpace(name.Text)) return;
            _vault.Data.Groups.Add(new HostGroup { Name = name.Text.Trim(), ParentId = (parent.SelectedItem as GroupChoice)?.Id });
            await SaveAsync(); RefreshHosts();
        }
    }

    private async Task ManageGroups()
    {
        if (_vault is null) return;
        var groups = _vault.Data.Groups.ToList();
        var selection = new ComboBox { ItemsSource = groups, MinWidth = 300, SelectedIndex = groups.Count > 0 ? 0 : -1 };
        var dialog = new Window { Title = "Groups", Width = 520, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.Content = DialogBody(new StackPanel { Margin = new Thickness(20, 20, 20, 12), Spacing = 10, Children = { Text("Choose a group"), selection } }, Btn("Add", () => dialog.Close(1)), Btn("Rename", () => dialog.Close(2)), Btn("Delete", () => dialog.Close(3)));
        int result = await dialog.ShowDialog<int>(this);
        if (result == 1) { await EditGroup(); return; }
        if (selection.SelectedItem is not HostGroup group) return;
        if (result == 2)
        {
            var name = Box(group.Name);
            if (await Form("Rename group", ("Name *", name)) && !string.IsNullOrWhiteSpace(name.Text))
            { group.Name = name.Text.Trim(); await SaveAsync(); RefreshHosts(); }
        }
        else if (result == 3 && await Confirm("Delete group", $"Delete {group.Name}? Hosts and subgroups will move to this group's parent."))
        {
            foreach (var host in _vault.Data.Hosts.Where(h => h.GroupId == group.Id)) host.GroupId = group.ParentId;
            foreach (var child in _vault.Data.Groups.Where(g => g.ParentId == group.Id)) child.ParentId = group.ParentId;
            foreach (var snippet in _vault.Data.Snippets.Where(s => s.GroupId == group.Id)) snippet.GroupId = group.ParentId;
            _vault.Data.Groups.Remove(group); await SaveAsync(); RefreshHosts();
        }
    }

    private static void SelectDefaultOnFocus(TextBox box)
{
    bool firstFocus = true;

    box.GotFocus += (_, _) =>
    {
        if (!firstFocus)
            return;

        firstFocus = false;

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            box.SelectAll();
        });
    };
}
private async Task EditHost(SavedHost? host = null)
    {
        if (_vault is null) return;
        var item = host ?? new SavedHost();
        var name = Box(item.Name); var address = Box(item.Address); var port = Box(item.Port.ToString());
        var method = new ComboBox { ItemsSource = new[] { "SSH", "RDP", "Serial" }, SelectedItem = item.Method, MinWidth = 200 };
        var serial = Box(item.SerialPort); var baud = Box(item.BaudRate.ToString());
        var groups = new List<GroupChoice> { new(null, "Ungrouped") };
        groups.AddRange(_vault.Data.Groups.Select(g => new GroupChoice(g.Id, GroupPath(g.Id))));
        var group = new ComboBox { ItemsSource = groups, SelectedItem = groups.FirstOrDefault(g => g.Id == item.GroupId), MinWidth = 260 };
        var credentials = new List<CredentialChoice> { new(null, "None") };
        credentials.AddRange(_vault.Data.Credentials.Select(c => new CredentialChoice(c.Id, c.Name)));
        var credential = new ComboBox { ItemsSource = credentials, SelectedItem = credentials.FirstOrDefault(c => c.Id == item.CredentialId), MinWidth = 260 };
        var devices = new List<DeviceChoice> { new(null, "Detect automatically") };
        devices.AddRange(DeviceTypes.All.OrderBy(d => d.Value.Name, StringComparer.OrdinalIgnoreCase).Select(d => new DeviceChoice(d.Key, d.Value.Name)));
        var device = new ComboBox { ItemsSource = devices, SelectedItem = devices.FirstOrDefault(d => d.Id == item.DeviceType) ?? devices[0], MinWidth = 260 };
        var jumps = new List<SftpChoice> { new(null, "Direct") };
        jumps.AddRange(SftpHosts().Where(h => h.Id != item.Id && h.JumpHostId is null).Select(h => new SftpChoice(h, $"{h.Name} ({h.Address})")));
        var jump = new ComboBox { ItemsSource = jumps, SelectedItem = jumps.FirstOrDefault(j => j.Host?.Id == item.JumpHostId) ?? jumps[0], MinWidth = 260 };
        var favorite = new CheckBox { IsChecked = item.Favorite, Content = "Favorite" };
        var monitor = new CheckBox { IsVisible = TracksHosts, IsChecked = item.Monitor, Content = "Monitor reachability" };
        var resetHostKey = new CheckBox { IsChecked = false, Content = "Forget saved SSH host key (verify again on next connection)" };
        if (host is null)
{
    name.Text = "";
    name.PlaceholderText = "";

    port.Text = "";
    port.PlaceholderText = "22";

    serial.Text = "";
    serial.PlaceholderText = "COM1";

    baud.Text = "";
    baud.PlaceholderText = "9600";
}
        var login = CredentialPicker(credential);
        void ShowFields()
        {
            string kind = method.SelectedItem as string ?? "SSH";
            address.IsVisible = port.IsVisible = login.IsVisible = kind != "Serial";
            serial.IsVisible = baud.IsVisible = kind == "Serial";
            jump.IsVisible = kind == "SSH";
            resetHostKey.IsVisible = kind == "SSH" && host is not null;
            string usual = kind == "RDP" ? "3389" : "22";
            port.PlaceholderText = usual;
            if (port.Text == (kind == "RDP" ? "22" : "3389")) port.Text = usual;
        }
        method.SelectionChanged += (_, _) => ShowFields();
        ShowFields();
        string? CheckHostForm()
        {
            string kind = method.SelectedItem as string ?? "SSH";
            if (kind != "Serial" && PortProblem("Port", port.Text) is { } wrongPort) return wrongPort;
            if (kind == "Serial" && !string.IsNullOrWhiteSpace(baud.Text) && (!int.TryParse(baud.Text, out int speed) || speed < 1)) return "Baud must be a number, or blank for 9600.";
            bool jumps = kind == "SSH" && (jump.SelectedItem as SftpChoice)?.Host is not null;
            if ((jumps || kind != "SSH") && _vault?.Data.Hosts.FirstOrDefault(h => h.JumpHostId == item.Id) is { } other)
                return $"{other.Name} connects through this host, so this host must use SSH and stay on Direct.";
            return null;
        }
        if (!await Form(host is null ? "Add host" : "Edit host", CheckHostForm, ("Name *", name), ("Method", method), ("IP / FQDN *", address), ("Port", port),
                ("COM port", serial), ("Baud", baud), ("Group", group), ("Credential", login), ("Connect through", jump), ("Device type", device),
                ("Favorite", favorite), ("Monitor", monitor), ("Host key", resetHostKey))) return;
        // Blank fields get their usual value.
{
    if (string.IsNullOrWhiteSpace(port.Text))
        port.Text = port.PlaceholderText;

    if (string.IsNullOrWhiteSpace(serial.Text))
        serial.Text = "COM1";

    if (string.IsNullOrWhiteSpace(baud.Text))
        baud.Text = "9600";
}
if (!int.TryParse(port.Text, out int parsedPort) || parsedPort is < 1 or > 65535 ||
            !int.TryParse(baud.Text, out int parsedBaud) || parsedBaud < 1 || string.IsNullOrWhiteSpace(name.Text))
        { await Alert("Invalid values", "Enter a name, valid TCP port, and valid baud rate."); return; }
        bool usesSsh = (method.SelectedItem as string ?? "SSH") == "SSH";
        var through = usesSsh ? (jump.SelectedItem as SftpChoice)?.Host : null;
        if ((through is not null || !usesSsh) && _vault.Data.Hosts.FirstOrDefault(h => h.JumpHostId == item.Id) is { } user)
        { await Alert("One jump at a time", $"{user.Name} already connects through this host, so this host must use SSH and stay on Direct."); return; }
        item.JumpHostId = through?.Id;
        item.Name = name.Text.Trim(); item.Address = address.Text?.Trim() ?? "";
        item.Port = parsedPort; item.Method = (string?)method.SelectedItem ?? "SSH"; if (item.Method == "RDP") item.DetectedOs ??= "windows";
        item.SerialPort = serial.Text?.Trim() ?? "COM1"; item.BaudRate = parsedBaud;
        item.GroupId = (group.SelectedItem as GroupChoice)?.Id;
        item.CredentialId = (credential.SelectedItem as CredentialChoice)?.Id;
        item.DeviceType = (device.SelectedItem as DeviceChoice)?.Id;
        item.Favorite = favorite.IsChecked == true; item.Monitor = monitor.IsChecked == true;
        if (resetHostKey.IsChecked == true) item.PinnedHostKey = null;
        if (host is null) _vault.Data.Hosts.Add(item);
        CheckHost(item);
        await SaveAsync(); RefreshHosts();
    }

    private Button? _snippetButton;

    private Button SnippetsButton()
    {
        var button = Tool("Snippets", "M0,0H1V1H0Z", "Saved commands", () => _ = ManageSnippets());
        ((StackPanel)button.Content!).Children[0] = new TextBlock { Text = "{ }", FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
        return button;
    }

    // A group's snippets also apply to its subgroups.
    private bool SnippetFits(Snippet snippet, SavedHost host)
    {
        if (snippet.GroupId is null) return true;
        var visited = new HashSet<Guid>();
        var id = host.GroupId;
        while (id is Guid current && visited.Add(current))
        {
            if (current == snippet.GroupId) return true;
            id = _vault?.Data.Groups.FirstOrDefault(g => g.Id == current)?.ParentId;
        }
        return false;
    }

    private void ShowSnippetMenu()
    {
        if (_vault is null || _snippetButton is null || ActivePane() is not { Host: { } host } pane) return;
        var menu = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        foreach (var snippet in _vault.Data.Snippets.Where(s => SnippetFits(s, host)).OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase))
        {
            var item = new MenuItem { Header = new TextBlock { Text = snippet.Title } };
            ToolTip.SetTip(item, snippet.Command);
            item.Click += (_, _) => { pane.SendCommand(snippet.Command); Note($"Ran \"{snippet.Title}\" on {host.Name}."); };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = new TextBlock { Text = "No snippets for this host" }, IsEnabled = false });
        menu.Items.Add(new Separator());
        var manage = new MenuItem { Header = new TextBlock { Text = "Manage snippets..." } };
        manage.Click += (_, _) => _ = ManageSnippets();
        menu.Items.Add(manage);
        menu.ShowAt(_snippetButton);
    }

    // Runs once per vault, so a deleted default does not come back.
    private async Task AddDefaultSnippets()
    {
        if (_vault is null || _vault.Data.DefaultSnippetsAdded) return;
        const string update = "sudo apt update && sudo apt upgrade -y";
        if (_vault.Data.Snippets.All(s => s.Command != update)) _vault.Data.Snippets.Add(new Snippet { Title = "Update", Command = update });
        _vault.Data.DefaultSnippetsAdded = true;
        await SaveAsync();
    }

    private async Task ManageSnippets()
    {
        // Comes back to the list after each change, until the window is closed.
        while (_vault is not null)
        {
            var choices = _vault.Data.Snippets.OrderBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
                .Select(s => new SnippetChoice(s, $"{s.Title}  ({(s.GroupId is null ? "All" : GroupPath(s.GroupId))})")).ToList();
            var selection = new ComboBox { ItemsSource = choices, MinWidth = 380, SelectedIndex = choices.Count > 0 ? 0 : -1 };
            var dialog = new Window { Title = "Snippets", Width = 500, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            dialog.Content = DialogBody(new StackPanel { Margin = new Thickness(20, 20, 20, 12), Spacing = 10, Children = { Text(choices.Count > 0 ? "Choose a snippet" : "No snippets yet. Add your first one."), selection } },
                Btn("Add new", () => dialog.Close(1)), Btn("Edit selected", () => dialog.Close(2)), Btn("Delete selected", () => dialog.Close(3)));
            int result = await dialog.ShowDialog<int>(this);
            if (result == 0 || _vault is null) return;
            var chosen = (selection.SelectedItem as SnippetChoice)?.Snippet;
            if (result == 1) await EditSnippet(null);
            else if (chosen is null) continue;
            else if (result == 2) await EditSnippet(chosen);
            else if (await Confirm("Delete snippet", $"Delete {chosen.Title}?") && _vault is not null)
            {
                _vault.Data.Snippets.Remove(chosen);
                await SaveAsync();
            }
        }
    }

    private async Task EditSnippet(Snippet? snippet)
    {
        if (_vault is null) return;
        var title = Box(snippet?.Title ?? "", "Title");
        var command = new TextBox { Text = snippet?.Command ?? "", PlaceholderText = "Command", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 90, MinWidth = 470, FontFamily = new FontFamily("Consolas") };
        var groups = new List<GroupChoice> { new(null, "All") };
        groups.AddRange(_vault.Data.Groups.Select(g => new GroupChoice(g.Id, GroupPath(g.Id))).OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase));
        var group = new ComboBox { ItemsSource = groups, SelectedItem = groups.FirstOrDefault(g => g.Id == snippet?.GroupId) ?? groups[0], MinWidth = 260 };
        if (!await Form(snippet is null ? "New snippet" : "Edit snippet", ("Title *", title), ("Command *", command), ("Show for", group)) || _vault is null) return;
        if (string.IsNullOrWhiteSpace(title.Text) || string.IsNullOrWhiteSpace(command.Text)) { await Alert("Snippet not saved", "Enter a title and a command."); return; }
        var item = snippet ?? new Snippet();
        item.Title = title.Text.Trim();
        item.Command = command.Text.Trim();
        item.GroupId = (group.SelectedItem as GroupChoice)?.Id;
        if (snippet is null) _vault.Data.Snippets.Add(item);
        await SaveAsync();
    }

    private async Task EditCredentials()
    {
        if (_vault is null) return;
        var choices = _vault.Data.Credentials.ToList();
        var selection = new ComboBox { ItemsSource = choices, MinWidth = 280, SelectedIndex = choices.Count > 0 ? 0 : -1 };
        var pick = new Window { Title = "Credential profiles", Width = 460, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var edit = Btn("Edit selected", () => { pick.Close(1); });
        var add = Btn("Add new", () => { pick.Close(2); });
        var remove = Btn("Delete selected", () => { pick.Close(3); });
        pick.Content = DialogBody(new StackPanel { Margin = new Thickness(20, 20, 20, 12), Spacing = 10, Children = { Text("Choose credential profile"), selection } }, edit, add, remove);
        int result = await pick.ShowDialog<int>(this);
        if (result == 2) await EditCredential();
        else if (result == 1 && selection.SelectedItem is Credential profile) await EditCredential(profile);
        else if (result == 3 && selection.SelectedItem is Credential selected && await Confirm("Delete profile?", $"Delete {selected.Name}?"))
        {
            _vault.Data.Credentials.Remove(selected);
            foreach (var h in _vault.Data.Hosts.Where(h => h.CredentialId == selected.Id)) h.CredentialId = null;
            await SaveAsync(); RefreshHosts();
        }
    }

    private async Task EditCredential(Credential? profile = null)
    {
        if (_vault is null) return;
        var c = profile ?? new Credential();
        var name = Box(c.Name); var user = Box(c.UserName); var password = Secret(c.Password);
        if (profile is null)
        {
            name.Text = ""; name.PlaceholderText = "Profile name";
            user.Text = ""; user.PlaceholderText = "Username";
            password.PlaceholderText = "Password";
        }
        var privateKey = new TextBox { Text = c.PrivateKey, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 90, MinWidth = 470 };
        var passphrase = Secret(c.KeyPassphrase);
        var useKey = new CheckBox { IsChecked = c.UsePrivateKey, Content = "Authenticate with private key (PEM/OpenSSH)" };
        if (!await Form(profile is null ? "New credential" : "Edit credential", () => useKey.IsChecked == true && string.IsNullOrWhiteSpace(privateKey.Text) ? "Private key text is required to sign in with a key." : null, ("Profile name *", name), ("User *", user),
                ("Password", password), ("Private key text", privateKey), ("Key passphrase", passphrase), ("Key mode", useKey))) return;
        if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(user.Text)) { await Alert("Invalid credential", "Name and username are required."); return; }
        c.Name = name.Text.Trim(); c.UserName = user.Text.Trim(); c.Password = password.Text ?? "";
        c.PrivateKey = privateKey.Text ?? ""; c.KeyPassphrase = passphrase.Text ?? ""; c.UsePrivateKey = useKey.IsChecked == true;
        if (profile is null) _vault.Data.Credentials.Add(c);
        await SaveAsync();
    }

    private Control CredentialPicker(ComboBox combo)
    {
        var add = Btn("New credential", async () =>
        {
            if (_vault is null) return;
            var parent = TopLevel.GetTopLevel(combo) as Window;
            var known = _vault.Data.Credentials.Select(c => c.Id).ToHashSet();
            if (parent is not null) parent.IsEnabled = false;
            try { await EditCredential(); }
            finally { if (parent is not null) parent.IsEnabled = true; }
            var created = _vault?.Data.Credentials.FirstOrDefault(c => !known.Contains(c.Id));
            if (_vault is null || created is null) return;
            var choices = new List<CredentialChoice> { new(null, "None") };
            choices.AddRange(_vault.Data.Credentials.Select(c => new CredentialChoice(c.Id, c.Name)));
            combo.ItemsSource = choices;
            combo.SelectedItem = choices.First(c => c.Id == created.Id);
        });
        return Row(combo, add);
    }

    private async Task EditSelected() { if (Selected is { } item) await EditHost(item.Host); }
    private async Task DeleteSelected()
    {
        if (_vault is null || Selected is not { } item || !await Confirm("Delete host", $"Delete {item.Host.Name}?")) return;
        _vault.Data.Hosts.Remove(item.Host); await SaveAsync(); RefreshHosts();
    }
    private async Task DuplicateSelected()
    {
        if (_vault is null || Selected is not { } item) return;
        var copy = JsonSerializer.Deserialize<SavedHost>(JsonSerializer.Serialize(item.Host))!;
        copy.Id = Guid.NewGuid(); copy.Name += " (copy)";
        _vault.Data.Hosts.Add(copy); CheckHost(copy); await SaveAsync(); RefreshHosts();
    }
    private async Task ToggleFavorite()
    {
        if (Selected is not { } item) return;
        item.Host.Favorite = !item.Host.Favorite; await SaveAsync(); RefreshHosts();
    }

    private async Task QuickConnect()
    {
        var addr = Box("", "Host / IP"); var port = Box("22"); var user = Box(); var password = Secret();
        if (!await Form("Quick SSH (not saved)", () => PortProblem("Port", port.Text), ("Host *", addr), ("Port", port), ("Username *", user), ("Password", password))) return;
        if (string.IsNullOrWhiteSpace(port.Text)) port.Text = "22";
        if (!int.TryParse(port.Text, out int n) || n is < 1 or > 65535) { await Alert("Invalid port", "Port must be 1-65535."); return; }
        var host = new SavedHost { Name = addr.Text ?? "Quick connect", Address = addr.Text ?? "", Port = n };
        await StartSsh(host, new Credential { UserName = user.Text ?? "", Password = password.Text ?? "" });
    }

    // Shows unexpected errors instead of doing nothing.
    private async Task TryConnect()
    {
        try { await ConnectSelected(); }
        catch (Exception e) { await Alert("Could not connect", e.Message); }
    }

    private async Task ConnectSelected()
    {
        if (_vault is null || Selected is not { } item) return;
        SavedHost host = item.Host;
        if (host.Method == "RDP") { await StartRdp(host); return; }
        if (host.Method == "Serial") { await StartTerminal(new SerialTerminalSession(host), host.Name + " (serial)", host: host); return; }
        var cred = _vault.Data.Credentials.FirstOrDefault(c => c.Id == host.CredentialId);
        if (cred is null) { await Alert("No credentials", "Assign a credential profile to this host first."); return; }
        await StartSsh(host, cred);
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<SshTerminalSession, byte> _liveSessions = new();

    private bool HasLiveSession(Guid hostId)
    {
        foreach (var session in _liveSessions.Keys)
            if (!session.IsLive) _liveSessions.TryRemove(session, out _);
        return _liveSessions.Keys.Any(s => s.HostId == hostId);
    }

    private SavedHost? JumpHostOf(SavedHost host) => host.JumpHostId is Guid id ? _vault?.Data.Hosts.FirstOrDefault(h => h.Id == id) : null;

    private JumpRoute? RouteFor(SavedHost host)
    {
        if (_vault is null || host.JumpHostId is null) return null;
        var jump = JumpHostOf(host) ?? throw new InvalidOperationException($"The jump host for {host.Name} was deleted. Edit {host.Name} and choose another one.");
        if (jump.JumpHostId is not null) throw new InvalidOperationException($"{jump.Name} uses a jump host itself. nssh supports one jump at a time.");
        var credential = _vault.Data.Credentials.FirstOrDefault(c => c.Id == jump.CredentialId)
            ?? throw new InvalidOperationException($"The jump host {jump.Name} has no credential.");
        return new JumpRoute(jump, credential, key => VerifyHostKey(jump, key));
    }

    private async Task StartSsh(SavedHost host, Credential credential)
    {
        JumpRoute? route;
        try { route = RouteFor(host); }
        catch (InvalidOperationException e) { await Alert("Jump host problem", e.Message); return; }
        var session = new SshTerminalSession(host, credential, key => VerifyHostKey(host, key), route);
        session.Stopped += () => Dispatcher.UIThread.Post(() => { if (_vault?.Data.Hosts.Contains(host) == true) CheckHost(host); });
        session.OsDetected += os => Dispatcher.UIThread.Post(async () =>
        {
            if (_vault is null || !_vault.Data.Hosts.Contains(host) || host.DetectedOs == os) return;
            host.DetectedOs = os;
            await SaveAsync();
            RefreshHosts();
        });
        await StartTerminal(session, host.Name, _vault?.Data.Hosts.Contains(host) == true ? credential.Password : null, credential.UserName, host);
        if (session.IsLive) _liveSessions.TryAdd(session, 0);
        if (_vault?.Data.Hosts.Contains(host) == true) CheckHost(host);
    }

    private async Task<bool> VerifyHostKey(SavedHost host, string key)
    {
        if (!string.IsNullOrEmpty(host.PinnedHostKey)) return string.Equals(host.PinnedHostKey, key, StringComparison.Ordinal);
        var approved = await Dispatcher.UIThread.InvokeAsync(() => Confirm("New SSH host key",
            $"First connection to {host.Address}:{host.Port}.\n\nHost key: {key}\n\nVerify it against a trusted source before selecting Trust."));
        if (!approved) return false;
        if (_vault is null) return false;
        host.PinnedHostKey = key;
        await Dispatcher.UIThread.InvokeAsync(() => SaveAsync());
        return true;
    }

    private async Task StartTerminal(ITerminalSession session, string title, string? password = null, string? userName = null, SavedHost? host = null)
    {
        if (_vault is null) { session.Dispose(); return; }
        var pane = new TerminalPane(session, title, () => Touch());
        _terminals.Add(pane); pane.Host = host; pane.Notice += Note;
        // Close the tab after a normal exit. Dropped connections stay open so the output can be read.
        session.Ended += text =>
        {
            if (text is not ("SSH session closed." or "PowerShell exited.")) return;
            Dispatcher.UIThread.Post(() => DispatcherTimer.RunOnce(
                () => { if (_terminals.Contains(pane)) CloseTab(pane); }, TimeSpan.FromSeconds(1)));
        };
         if (!string.IsNullOrEmpty(password)) pane.SetPassword(password, userName ?? "");
        var tab = new TabItem { Header = TabHeader(title, () => CloseTab(pane)), Tag = pane.View };
        pane.Tab = tab;
        _tabs.Add(tab); if (_tabControl is not null) _tabControl.SelectedItem = tab;
        try { await pane.StartAsync(); }
        catch (Exception e)
        {
            if (_vault is null) return; // Locked while connecting.
            await Alert(e is HostKeyChangedException ? "WARNING: host key changed" : "Connection failed", e.Message);
            CloseTab(pane);
        }
    }
    private void CloseTab(TerminalPane pane)
    {
        pane.Dispose(); _terminals.Remove(pane);
        if (pane.Tab is not null) _tabs.Remove(pane.Tab);
    }

    private List<SavedHost> SftpHosts() => _vault is null ? new() : _vault.Data.Hosts
        .Where(h => h.Method == "SSH" && _vault.Data.Credentials.Any(c => c.Id == h.CredentialId))
        .OrderByDescending(h => h.Favorite).ThenBy(h => GroupPath(h.GroupId)).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList();

    private async Task OpenSftp()
    {
        if (_vault is null) return;
        var hosts = SftpHosts();
        if (hosts.Count == 0) { await Alert("No SSH hosts", "Add an SSH host with a credential first."); return; }
        var choices = new List<SftpChoice> { new(null, $"This PC ({Environment.MachineName})") };
        choices.AddRange(hosts.Select(h => new SftpChoice(h, $"{h.Name} ({h.Address})")));
        var first = new ComboBox { ItemsSource = choices, SelectedIndex = 0, MinWidth = 320 };
        var second = new ComboBox { ItemsSource = choices, SelectedIndex = 1, MinWidth = 320 };
        if (!await Form("SFTP connection", ("Host 1", first), ("Host 2", second)) || _vault is null) return;

        var pane = new SftpPane(this, SftpHosts, h => _vault?.Data.Credentials.FirstOrDefault(c => c.Id == h.CredentialId),
            VerifyHostKey, _vault.Data.Options.LocalSftpDirectory, RouteFor);
        _sftpPanes.Add(pane);
        var tab = new TabItem { Tag = pane.View };
        void CloseSftp() { pane.Dispose(); _sftpPanes.Remove(pane); _tabs.Remove(tab); }
        void ShowTitle() => tab.Header = TabHeader(pane.Title, CloseSftp);
        pane.TitleChanged += ShowTitle;
        ShowTitle();
        _tabs.Add(tab); if (_tabControl is not null) _tabControl.SelectedItem = tab;
        await pane.OpenAsync((first.SelectedItem as SftpChoice)?.Host, (second.SelectedItem as SftpChoice)?.Host);
    }

    private void SetTerminalFontSize(int size)
    {
        TerminalPane.FontSize = size;
        foreach (var terminal in _terminals) terminal.ApplyFontSize();
    }

    private async Task SettingsDialog()
    {
        if (_vault is null) return;
        var options = _vault.Data.Options;
        var autolock = new ComboBox { ItemsSource = new[] { "Never", "5 minutes", "15 minutes", "30 minutes" }, SelectedIndex = options.AutoLockMinutes switch { 5 => 1, 15 => 2, 30 => 3, _ => 0 } };
        var lockWithWindows = new CheckBox { Content = "Lock when Windows locks or sleeps (closes open sessions)", IsChecked = options.LockWithWindows };
        var track = new CheckBox { Content = "Track availability (green and red dots)", IsChecked = options.TrackAvailability };
        var localDir = Box(options.LocalSftpDirectory, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        localDir.MinWidth = 460;
        var browse = Btn("Browse", async () =>
        {
            if (TopLevel.GetTopLevel(localDir) is not { } top) return;
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Default local SFTP folder", AllowMultiple = false });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } chosen) localDir.Text = chosen;
        });
        var forget = new CheckBox { Content = "Stop unlocking automatically on app launch", IsEnabled = RememberedPassword.TryGet(_vault.PathName) is not null };
        var fontSize = new Slider { Minimum = 8, Maximum = 32, Value = TerminalPane.FontSize, TickFrequency = 1, IsSnapToTickEnabled = true, Width = 380 };
        var fontLabel = Text(TerminalPane.FontSize.ToString(), 12);
        fontSize.ValueChanged += (_, _) =>
        {
            fontLabel.Text = ((int)fontSize.Value).ToString();
            SetTerminalFontSize((int)fontSize.Value);
        };
        string? CheckFolder()
        {
            string chosenFolder = (localDir.Text ?? "").Trim().Trim('"');
            return chosenFolder.Length > 0 && !Directory.Exists(chosenFolder) ? "The default local SFTP folder does not exist." : null;
        }
        if (!await Form("Settings", CheckFolder, ("Auto lock", autolock), ("", lockWithWindows), ("", track),
                ("Default local SFTP folder", Row(localDir, browse)), ("Terminal font size", Row(fontSize, fontLabel)), ("", forget)) || _vault is null)
        {
            SetTerminalFontSize(Math.Clamp(_settings.TerminalFontSize, 8, 32));
            return;
        }
        _settings.TerminalFontSize = TerminalPane.FontSize;
        try { _settings.Save(); } catch (Exception e) { Note("Could not save the font size: " + e.Message); }

        string folder = (localDir.Text ?? "").Trim().Trim('"');
        if (folder.Length > 0 && !Directory.Exists(folder)) { await Alert("Folder not found", "The default local SFTP folder does not exist: " + folder); return; }

        _vault.Data.Options.AutoLockMinutes = autolock.SelectedIndex switch { 1 => 5, 2 => 15, 3 => 30, _ => 0 };
        _vault.Data.Options.LocalSftpDirectory = folder;
        _vault.Data.Options.LockWithWindows = lockWithWindows.IsChecked == true;
        bool tracked = TracksHosts;
        _vault.Data.Options.TrackAvailability = track.IsChecked == true;
        if (tracked != TracksHosts) { _states.Clear(); RefreshHosts(); CheckAll(); }
        await SaveAsync();
        if (forget.IsChecked == true) RememberedPassword.Clear();
    }

    private async Task ChangeMasterPassword()
    {
        if (_vault is null) return;
        var current = Secret(); var first = Secret(); var second = Secret();
        if (!await Form("Change vault password", () => first.Text != second.Text ? "The new passwords do not match." : null, ("Current password *", current), ("New password *", first), ("Repeat new password *", second)) || _vault is null) return;
        string newPassword = first.Text ?? "";
        if (newPassword.Length == 0) { await Alert("Password not changed", "Enter a new password."); return; }
        if (newPassword != second.Text) { await Alert("Password not changed", "The new passwords do not match."); return; }
        try
        {
            var vault = _vault;
            Note("Changing vault password...");
            if (!await vault.VerifyPasswordAsync(current.Text ?? ""))
            {
                Note("Vault password not changed.");
                await Alert("Password not changed", "The current password is wrong.");
                return;
            }
            if (!ReferenceEquals(vault, _vault)) return;
            await vault.ChangePasswordAsync(newPassword);
            if (RememberedPassword.TryGet(vault.PathName) is not null) RememberedPassword.Save(vault.PathName, newPassword);
            Note("Vault password changed.");
        }
        catch (Exception e) { await Alert("Password change failed", e.Message); }
    }

    private async Task RestartElevated()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!await Confirm("Restart elevated?", "Close all sessions and relaunch nssh as Administrator? You will unlock the vault again.")) return;
        try
        {
            string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate executable.");
            // This button restarts the entire app; it does not elevate only one tab.
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            Close();
        }
        catch (System.ComponentModel.Win32Exception) { Note("Elevation was canceled or failed."); }
        catch (Exception e) { await Alert("Elevation failed", e.Message); }
    }

    private readonly SemaphoreSlim _checkLimit = new(20);

    private bool TracksHosts => _vault?.Data.Options.TrackAvailability != false;

    private void CheckAll()
    {
        if (_vault is null) return;
        foreach (var host in _vault.Data.Hosts.ToArray()) CheckHost(host);
    }

    private void CheckHost(SavedHost host)
    {
        if (_vault is null) return;
        if (!host.Monitor || !TracksHosts) { _states.Remove(host.Id); return; }
        _monitorStop ??= new CancellationTokenSource();
        var token = _monitorStop.Token;
        var probe = JumpHostOf(host) ?? host; // A hidden server cannot be checked directly.
        UpdateStatus(host.Id, "Checking");
        _ = Task.Run(async () =>
        {
            try
            {
                await _checkLimit.WaitAsync(token);
                try
                {
                    bool reachable = HasLiveSession(host.Id) || HasLiveSession(probe.Id) || await IsReachable(probe, token);
                    Dispatcher.UIThread.Post(() => { if (_vault is not null && !token.IsCancellationRequested) UpdateStatus(host.Id, reachable ? "Online" : "Offline"); });
                }
                finally { _checkLimit.Release(); }
            }
            catch (OperationCanceledException) { }
        });
    }

    private void UpdateStatus(Guid id, string state)
    {
        if (state == "Checking" && _states.ContainsKey(id)) return;
        _states[id] = state;
        var item = _hostItems.OfType<HostItem>().FirstOrDefault(h => h.Host.Id == id);
        if (item is not null) { item.State = state; item.LastCheck = DateTime.Now.ToString("HH:mm:ss"); }
    }
    private static async Task<bool> IsReachable(SavedHost host, CancellationToken token)
    {
        try
        {
            if (host.Method == "Serial") return SerialPort.GetPortNames().Contains(host.SerialPort, StringComparer.OrdinalIgnoreCase);
            using var tcp = new TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync(host.Address, host.Port, timeout.Token); return true;
        }
        catch { return false; }
    }

    // Content on top, buttons in the bottom right corner.
    private static Control DialogBody(Control body, params Control[] buttons)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(20, 4, 18, 16) }.AddChildren(buttons);
        var layout = new DockPanel();
        DockPanel.SetDock(bar, Dock.Bottom);
        layout.Children.Add(bar);
        layout.Children.Add(new ScrollViewer { Content = body });
        return layout;
    }

    // Blank is fine, because the usual value is used.
    private static string? PortProblem(string label, string? text) =>
        string.IsNullOrWhiteSpace(text) || (int.TryParse(text, out int number) && number is >= 1 and <= 65535) ? null : $"{label} must be 1-65535, or blank.";

    private Task<bool> Form(string title, params (string, Control)[] fields) => Form(title, () => null, fields);

    // A label that ends in * is required. The check returns a problem to show, or null.
    private async Task<bool> Form(string title, Func<string?> check, params (string, Control)[] fields)
    {
        var dialog = new Window { Title = title, Width = 650, MaxHeight = 780, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = new SolidColorBrush(Color.Parse("#101218")) };
        var stack = new StackPanel { Spacing = 6, Margin = new Thickness(20, 20, 20, 12) };
        foreach (var (name, control) in fields)
        {
            if (name.Length > 0)
            {
                // A label hides together with its field.
                var label = Text(name, 12);
                label.IsVisible = control.IsVisible;
                control.PropertyChanged += (_, change) => { if (change.Property == IsVisibleProperty) label.IsVisible = control.IsVisible; };
                stack.Children.Add(label);
            }
            stack.Children.Add(control);
        }
        string accept = title == "SFTP connection" || title.StartsWith("Quick SSH") ? "Connect"
            : title is "Settings" or "Change vault password" ? "Apply" : "Save / OK";
        var error = new TextBlock { IsVisible = false, FontSize = 12.5, Foreground = new SolidColorBrush(Color.Parse("#FF7B72")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, 0, 20, 8) };
        void Submit()
        {
            string? problem = null;
            foreach (var (field, input) in fields)
            {
                if (!field.EndsWith(" *") || !input.IsVisible || input is not TextBox box || !string.IsNullOrWhiteSpace(box.Text)) continue;
                problem = field.Substring(0, field.Length - 2) + " is required.";
                box.Focus();
                break;
            }
            problem ??= check();
            if (problem is null) { dialog.Close(true); return; }
            error.Text = problem;
            error.IsVisible = true;
        }
        var layout = (DockPanel)DialogBody(stack, Btn(accept, Submit), Btn("Cancel", () => dialog.Close(false)));
        DockPanel.SetDock(error, Dock.Bottom);
        layout.Children.Insert(1, error); // Just above the buttons.
        dialog.Content = layout;
        return await dialog.ShowDialog<bool>(this);
    }
    internal async Task Alert(string title, string message)
    {
        var dialog = new Window { Title = title, Width = 530, MaxHeight = 780, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.Content = DialogBody(new StackPanel { Margin = new Thickness(20, 20, 20, 12), Children = { Text(message) } }, Btn("OK", () => dialog.Close()));
        await dialog.ShowDialog(this);
    }
    private async Task<bool> Confirm(string title, string message)
    {
        var dialog = new Window { Title = title, Width = 570, MaxHeight = 780, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.Content = DialogBody(new StackPanel { Margin = new Thickness(20, 20, 20, 12), Children = { Text(message) } },
            Btn(title == "New SSH host key" ? "Trust" : "Yes", () => dialog.Close(true)), Btn("Cancel", () => dialog.Close(false)));
        return await dialog.ShowDialog<bool>(this);
    }

    private sealed record GroupHeader(Guid Id, string Name, int Count, int Depth, bool Collapsed);
    private sealed record DeviceChoice(string? Id, string Name) { public override string ToString() => Name; }
    private sealed record SftpChoice(SavedHost? Host, string Name) { public override string ToString() => Name; }
    private sealed record SnippetChoice(Snippet Snippet, string Name) { public override string ToString() => Name; }
    private sealed record GroupChoice(Guid? Id, string Name) { public override string ToString() => Name; }
    private sealed record CredentialChoice(Guid? Id, string Name) { public override string ToString() => Name; }
    private sealed class HostItem : System.ComponentModel.INotifyPropertyChanged
{
    public required SavedHost Host { get; init; }

    public required string Display { get; init; }

    private string _state = "Unknown";

    public string State
    {
        get => _state;
        set
        {
            _state = value;
            PropertyChanged?.Invoke(this, new(nameof(State)));
            PropertyChanged?.Invoke(this, new(nameof(StatusBrush)));
        }
    }

    public string LastCheck { get; set; } = "";
    public int Indent { get; init; }

    public IBrush StatusBrush => State switch
    {
        "Online" => Brushes.LimeGreen,
        "Offline" => Brushes.Red,
        "Checking" => Brushes.Orange,
        _ => Brushes.Gray
    };

    public string Summary => Display;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}
}

internal static class UiExtensions
{
    public static StackPanel AddChildren(this StackPanel panel, params Control[] children)
    { foreach (var child in children) panel.Children.Add(child); return panel; }
}


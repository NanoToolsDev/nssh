using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using nssh.Models;
using nssh.Services;

namespace nssh.Views;

// Two file lists next to each other. Each side is this PC or any saved SSH host.
public sealed class SftpPane : IDisposable
{
    private sealed record Entry(string Name, bool IsFolder, long Size, DateTime Modified, ISftpFile? Remote = null);

    private sealed class Side
    {
        public readonly ObservableCollection<Entry> Items = new();
        public readonly TextBox PathBox = new();
        public readonly TextBlock Title = new() { FontSize = 12.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        public readonly TextBlock CopyLabel = new() { VerticalAlignment = VerticalAlignment.Center };
        public ListBox List = null!;
        public Border Frame = null!;
        public readonly TextBlock DropText = new() { FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        public readonly Border DropHint = new() { IsVisible = false, IsHitTestVisible = false, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(2), BorderBrush = new SolidColorBrush(Color.Parse("#2F6FEB")), Background = new SolidColorBrush(Color.Parse("#992F6FEB")) };
        public SavedHost? Host;      // Null means this PC.
        public SftpClient? Client;
        public IDisposable? Tunnel;
        public string Folder = "";
        public bool Ready;
        public string Name => !Ready ? "Not connected" : Host?.Name ?? Environment.MachineName;
    }

    private const string FolderIcon = "M1,3H6L8,5H15V13H1Z";
    private const string FileIcon = "M3,1H9L13,5V15H3Z";
    private const string UpIcon = "M8,2L14,8H10V14H6V8H2Z";
    private const string RightIcon = "M14,8L8,14V10H2V6H8V2Z";
    private const string LeftIcon = "M2,8L8,2V6H14V10H8V14Z";
    private const string DownArrow = "M2,5L14,5L8,11Z";
    private const string RefreshIcon = "M8,2A6,6 0 1 0 14,8H12A4,4 0 1 1 8,4V7L13,3.5L8,0Z";
    private const string CrossIcon = "M3,1.5L8,6.5L13,1.5L14.5,3L9.5,8L14.5,13L13,14.5L8,9.5L3,14.5L1.5,13L6.5,8L1.5,3Z";
    private const string ColumnWidths = "42*,26*,19*,13*";

    private readonly MainWindow _owner;
    private readonly Func<IReadOnlyList<SavedHost>> _hosts;
    private readonly Func<SavedHost, Credential?> _credential;
    private readonly Func<SavedHost, string, Task<bool>> _verify;
    private readonly string _localDir;
    private readonly Func<SavedHost, JumpRoute?> _route;
    private readonly Side _first = new();
    private readonly Side _second = new();
    private readonly TextBlock _status = new() { FontSize = 12, Margin = new Thickness(4, 6), TextWrapping = TextWrapping.Wrap };
    private bool _busy;
    private bool _disposed;

    public Control View { get; }
    public event Action? TitleChanged;
    public string Title => (_first.Ready && _first.Host is null ? _second.Name
        : _second.Ready && _second.Host is null ? _first.Name
        : _first.Name + " + " + _second.Name) + " / SFTP";

    public SftpPane(MainWindow owner, Func<IReadOnlyList<SavedHost>> hosts, Func<SavedHost, Credential?> credential,
        Func<SavedHost, string, Task<bool>> verify, string? localDir, Func<SavedHost, JumpRoute?> route)
    {
        _owner = owner; _hosts = hosts; _credential = credential; _verify = verify; _route = route;
        _localDir = Directory.Exists(localDir) ? localDir : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*") };
        columns.ColumnDefinitions[0].MinWidth = 220;
        columns.ColumnDefinitions[2].MinWidth = 220;
        var divider = new GridSplitter { ResizeDirection = GridResizeDirection.Columns, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        var left = Build(_first, _second, RightIcon);
        var right = Build(_second, _first, LeftIcon);
        Grid.SetColumn(divider, 1);
        Grid.SetColumn(right, 2);
        columns.Children.Add(divider);
        columns.Children.Add(left);
        columns.Children.Add(right);

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(8) };
        _cancelButton = Make("Cancel", CrossIcon, () => _cancel?.Cancel());
        _cancelButton.IsVisible = false;
        DockPanel.SetDock(_cancelButton, Dock.Right);
        DockPanel.SetDock(_progress, Dock.Right);
        var footer = new DockPanel();
        footer.Children.Add(_cancelButton);
        footer.Children.Add(_progress);
        footer.Children.Add(_status);
        Grid.SetRow(footer, 1);
        root.Children.Add(columns);
        root.Children.Add(footer);
        var ghostParts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        ghostParts.Children.Add(new PathIcon { Data = Geometry.Parse(FileIcon), Width = 14, Height = 14 });
        ghostParts.Children.Add(_ghostText);
        _ghost.Child = ghostParts;
        var overlay = new Canvas { IsHitTestVisible = false };
        overlay.Children.Add(_ghost);
        Grid.SetRowSpan(overlay, 2);
        root.Children.Add(overlay);
        root.AddHandler(InputElement.PointerMovedEvent, OnDragMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        root.AddHandler(InputElement.PointerReleasedEvent, OnDragReleased, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        root.PointerCaptureLost += (_, _) => EndDrag();
        root.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (!_dragging || e.Key != Key.Escape) return;
            e.Handled = true;
            EndDrag();
            _status.Text = "Copy canceled.";
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        View = root;
        UpdateNames();
    }

    public Task OpenAsync(SavedHost? first, SavedHost? second) => Run(async () =>
    {
        await SetHost(_first, first);
        await SetHost(_second, second);
    });

    private Control Build(Side side, Side other, string arrow)
    {
        side.List = MakeList(side.Items);
        side.List.AddHandler(InputElement.PointerPressedEvent, (_, e) => OnDragPressed(side, e), Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        side.List.DoubleTapped += (_, tap) =>
        {
            if (tap.Source is not Border { Tag: CheckArea } && (tap.Source as StyledElement)?.DataContext is Entry { IsFolder: true } e) _ = Run(() => Load(side, Join(side, e.Name)));
        };
        side.List.ContextRequested += (_, e) =>
        {
            e.Handled = true;
            var clicked = (e.Source as StyledElement)?.DataContext as Entry;
            if (clicked is null) side.List.SelectedItems?.Clear(); else if (!Selected(side).Contains(clicked)) SelectOnly(side, clicked);
            ShowFileMenu(side, other, Selected(side));
        };
        side.List.KeyDown += (_, e) =>
        {
            if (_dragging) return;
            if (e.Key == Key.F5) { e.Handled = true; _ = Run(() => Load(side, side.Folder)); return; }
            var selected = Selected(side);
            if (selected.Count == 0) return;
            if (e.Key == Key.Delete) { e.Handled = true; _ = Run(() => Delete(side, selected)); }
            else if (e.Key == Key.F2 && selected.Count == 1) { e.Handled = true; _ = Run(() => Rename(side, selected[0])); }
        };
        side.PathBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            string path = side.PathBox.Text ?? "";
            _ = Run(() => Load(side, path));
        };

        var change = Make("Change host", DownArrow, () => { });
        var changeParts = (StackPanel)change.Content!;
        var changeArrow = changeParts.Children[0];
        changeParts.Children.RemoveAt(0);
        changeParts.Children.Add(changeArrow);
        change.Click += (_, _) => ShowHostMenu(side, change);
        DockPanel.SetDock(change, Dock.Right);
        var top = new DockPanel();
        top.Children.Add(change);
        top.Children.Add(side.Title);
        var heading = new Border { Background = Paint("#1F2633"), BorderBrush = Paint("#343C4B"), BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(10, 4, 6, 4), Child = top };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(4, 0, 0, 0) };
        buttons.Children.Add(Make("", UpIcon, () => _ = Run(() => Load(side, Up(side)))));
        buttons.Children.Add(Make("", RefreshIcon, () => { string path = side.PathBox.Text ?? ""; _ = Run(() => Load(side, path)); }));
        DockPanel.SetDock(buttons, Dock.Right);
        var bar = new DockPanel { Margin = new Thickness(8, 8, 8, 4) };
        bar.Children.Add(buttons);
        bar.Children.Add(side.PathBox);

        var copyContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        copyContent.Children.Add(new PathIcon { Data = Geometry.Parse(arrow), Width = 12, Height = 12 });
        copyContent.Children.Add(side.CopyLabel);
        var copy = new Button { Content = copyContent, Padding = new Thickness(9, 5), Margin = new Thickness(8, 6, 8, 8) };
        copy.Classes.Add("primary");
        copy.Click += (_, _) => _ = Run(() => Copy(side, other));

        side.List.Margin = new Thickness(4, 0);
        var header = (Grid)side.List.Tag!;
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto") };
        Grid.SetRow(bar, 1); Grid.SetRow(header, 2); Grid.SetRow(side.List, 3); Grid.SetRow(copy, 4);
        grid.Children.Add(heading); grid.Children.Add(bar); grid.Children.Add(header); grid.Children.Add(side.List); grid.Children.Add(copy);
        side.DropHint.Child = side.DropText;
        Grid.SetRowSpan(side.DropHint, 5);
        grid.Children.Add(side.DropHint);
        side.Frame = new Border { BorderBrush = Paint("#343C4B"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), ClipToBounds = true, Child = grid };
        return side.Frame;
    }

    private void ShowHostMenu(Side side, Button button)
    {
        var menu = new MenuFlyout();
        void Add(string text, SavedHost? host, bool current)
        {
            var item = new MenuItem { Header = new TextBlock { Text = text }, IsEnabled = !current };
            item.Click += (_, _) => _ = Run(() => SetHost(side, host));
            menu.Items.Add(item);
        }
        Add($"This PC ({Environment.MachineName})", null, side.Ready && side.Host is null);
        menu.Items.Add(new Separator());
        // The current host stays selectable, so choosing it again reconnects.
        foreach (var host in _hosts()) Add($"{host.Name} ({host.Address})", host, false);
        menu.ShowAt(button);
    }

    // Keeps the old host if the new one cannot be reached.
    private async Task SetHost(Side side, SavedHost? host)
    {
        SftpClient? client = null;
        IDisposable? tunnel = null;
        string folder = _localDir;
        if (host is not null)
        {
            if (_credential(host) is not { } credential) { _status.Text = $"{host.Name} has no credential."; return; }
            _status.Text = $"Connecting to {host.Name}...";
            try
            {
                (client, tunnel) = await SshConnectionFactory.ConnectAsync(info => new SftpClient(info), host, credential, _route(host), key => _verify(host, key));
                folder = client.WorkingDirectory;
            }
            catch (Exception e)
            {
                client?.Dispose();
                tunnel?.Dispose();
                if (_disposed) return;
                _status.Text = $"Could not connect to {host.Name}.";
                await _owner.Alert(e is HostKeyChangedException ? "WARNING: host key changed" : $"Could not connect to {host.Name}", e.Message);
                return;
            }
        }
        if (_disposed) { client?.Dispose(); tunnel?.Dispose(); return; }
        var old = side.Client;
        var oldTunnel = side.Tunnel;
        side.Client = client;
        side.Tunnel = tunnel;
        side.Host = host;
        side.Ready = true;
        side.Items.Clear();
        UpdateNames();
        if (old is not null) _ = Task.Run(() => { try { old.Dispose(); } catch { } oldTunnel?.Dispose(); });
        await Load(side, folder);
    }

    private void UpdateNames()
    {
        foreach (var (side, other) in new[] { (_first, _second), (_second, _first) })
        {
            string details = !side.Ready ? "" : side.Host is null ? "This PC  -  " + Environment.MachineName
                : $"{_credential(side.Host)?.UserName}@{side.Host.Name} ({side.Host.Address})";
            side.Title.Text = side.Ready ? details : "Not connected";
            side.CopyLabel.Text = other.Ready ? "Copy to " + other.Name : "Copy";
        }
        TitleChanged?.Invoke();
    }

    private async Task Run(Func<Task> work)
    {
        if (_disposed) return;
        if (_busy) { _status.Text = "Please wait for the current operation to finish."; return; }
        _busy = true;
        try { await work(); }
        catch (Exception e) { if (!_disposed) _status.Text = "Error: " + e.Message; }
        finally { _busy = false; }
    }

    private async Task Load(Side side, string path)
    {
        if (!side.Ready) { _status.Text = "Choose a host first."; return; }
        var client = side.Client;
        _status.Text = "Loading " + path;
        var (folder, entries) = await Task.Run(() =>
        {
            if (client is null)
            {
                var info = new DirectoryInfo(path);
                return (info.FullName, info.GetFileSystemInfos()
                    .Select(i => new Entry(i.Name, i is DirectoryInfo, i is FileInfo f ? f.Length : 0, i.LastWriteTime))
                    .OrderByDescending(e => e.IsFolder).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList());
            }
            return (path, client.ListDirectory(path)
                .Where(f => f.Name is not "." and not "..")
                .Select(f => new Entry(f.Name, f.IsDirectory, f.Length, f.LastWriteTime, f))
                .OrderByDescending(e => e.IsFolder).ThenBy(e => e.Name, StringComparer.Ordinal).ToList());
        });
        if (_disposed) return;
        side.Folder = folder;
        side.PathBox.Text = folder;
        side.Items.Clear();
        foreach (var entry in entries) side.Items.Add(entry);
        _status.Text = $"{entries.Count} items in {folder} on {side.Name}";
    }

    private readonly ProgressBar _progress = new() { IsVisible = false, Width = 180, MinWidth = 0, Height = 4, Maximum = 100, Margin = new Thickness(10, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = Paint("#2F6FEB") };
    private readonly Button _cancelButton;
    private CancellationTokenSource? _cancel;

    private sealed record CopyItem(string Source, string Folder, string Target, string Name, long Size);

    // Everything is listed before the first file is copied.
    private sealed class CopyPlan
    {
        public readonly List<string> Folders = new();
        public readonly List<CopyItem> Files = new();
        public readonly List<string> Skipped = new();
    }

    private async Task Copy(Side from, Side to)
    {
        if (!from.Ready || !to.Ready) { _status.Text = "Connect both sides first."; return; }
        var items = Selected(from);
        if (items.Count == 0) { _status.Text = $"Select files or folders on {from.Name} to copy."; return; }

        if (from.Host?.Id == to.Host?.Id)
        {
            var comparison = from.Client is null ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string separator = from.Client is null ? "\\" : "/";
            string destination = to.Folder.TrimEnd('/', '\\') + separator;
            if (string.Equals(from.Folder.TrimEnd('/', '\\') + separator, destination, comparison)) { _status.Text = "Both sides show the same folder."; return; }
            if (items.FirstOrDefault(i => i.IsFolder && destination.StartsWith(Join(from, i.Name) + separator, comparison)) is { } parent)
            { _status.Text = $"{parent.Name} cannot be copied into itself."; return; }
        }

        var reader = from.Client;
        var writer = to.Client;
        string sourceFolder = from.Folder, targetFolder = to.Folder;
        var stop = _cancel = new CancellationTokenSource();
        var token = stop.Token;
        var failures = new List<string>();
        CopyPlan? plan = null;
        int copied = 0;
        bool canceled = false;
        _cancelButton.IsVisible = true;
        try
        {
            _status.Text = "Looking at what to copy...";
            plan = await Task.Run(() => MakePlan(reader, writer is null, items, sourceFolder, targetFolder, token));
            var existing = await Task.Run(() => FindExisting(writer, plan, token));
            var files = plan.Files;
            if (existing.Count > 0)
            {
                int choice = await AskExisting(plan.Files.Where(x => existing.Contains(x.Target)).Select(x => x.Name).ToList(), to.Name);
                if (choice == 0) { _status.Text = "Not copied."; return; }
                if (choice == 2) files = plan.Files.Where(x => !existing.Contains(x.Target)).ToList();
            }
            _progress.Value = 0;
            _progress.IsVisible = true;
            await Task.Run(() => copied = CopyAll(reader, writer, plan.Folders, files, existing, failures, token));
        }
        catch (OperationCanceledException) { canceled = true; }
        finally
        {
            _cancelButton.IsVisible = false;
            _progress.IsVisible = false;
            _cancel = null;
        }
        if (_disposed) return;
        await Load(to, to.Folder);
        string result = plan is { Files.Count: 0, Folders.Count: > 0 } ? "Copied the folder" : copied == 1 ? "Copied 1 file" : $"Copied {copied} files";
        if (canceled) _status.Text = "Canceled.";
        else _status.Text = $"{result} from {from.Name} to {to.Name}" + (failures.Count > 0 ? $", {failures.Count} failed" : "") + (plan?.Skipped.Count > 0 ? $", {plan.Skipped.Count} skipped" : "");
        var problems = failures.Concat(plan?.Skipped ?? new()).ToList();
        if (!canceled && problems.Count > 0)
            await _owner.Alert("Some items were not copied", string.Join("\n", problems.Take(12)) + (problems.Count > 12 ? $"\n...and {problems.Count - 12} more" : ""));
    }

    private static string Combine(bool local, string folder, string name) => local ? Path.Combine(folder, name) : folder.TrimEnd('/') + "/" + name;

    private static CopyPlan MakePlan(SftpClient? reader, bool toThisPc, List<Entry> items, string sourceFolder, string targetFolder, CancellationToken token)
    {
        var plan = new CopyPlan();
        var seen = new HashSet<string>(toThisPc ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        bool Accept(string name, string target)
        {
            token.ThrowIfCancellationRequested();
            if (toThisPc && (name is "." or ".." || name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' ')))
            { plan.Skipped.Add($"{name}: this name is not valid on Windows"); return false; }
            if (!seen.Add(target)) { plan.Skipped.Add($"{name}: same name as another item, apart from upper and lower case"); return false; }
            return true;
        }

        void AddLocal(FileSystemInfo item, string folder)
        {
            string target = Combine(toThisPc, folder, item.Name);
            if (!Accept(item.Name, target)) return;
            if (item is DirectoryInfo directory)
            {
                if (item.LinkTarget is not null) { plan.Skipped.Add($"{item.Name}: link to a folder"); return; }
                plan.Folders.Add(target);
                FileSystemInfo[] children;
                try { children = directory.GetFileSystemInfos(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { plan.Skipped.Add($"{item.Name}: {e.Message}"); return; }
                foreach (var child in children) AddLocal(child, target);
            }
            else plan.Files.Add(new CopyItem(item.FullName, folder, target, item.Name, item is FileInfo { Exists: true } file ? file.Length : 0));
        }

        void AddRemote(ISftpFile item, string folder)
        {
            string target = Combine(toThisPc, folder, item.Name);
            if (!Accept(item.Name, target)) return;
            if (item.IsSymbolicLink)
            {
                // A link to a file copies the file. Links to folders could loop forever.
                try
                {
                    var real = reader!.GetAttributes(item.FullName);
                    if (real.IsRegularFile) { plan.Files.Add(new CopyItem(item.FullName, folder, target, item.Name, real.Size)); return; }
                }
                catch (Exception e) when (e is Renci.SshNet.Common.SshException) { }
                plan.Skipped.Add($"{item.Name}: link to a folder, or a broken link");
            }
            else if (item.IsDirectory)
            {
                plan.Folders.Add(target);
                List<ISftpFile> children;
                try { children = reader!.ListDirectory(item.FullName).Where(c => c.Name is not "." and not "..").ToList(); }
                catch (Renci.SshNet.Common.SftpPermissionDeniedException) { plan.Skipped.Add($"{item.Name}: no permission to open this folder"); return; }
                foreach (var child in children) AddRemote(child, target);
            }
            else if (item.IsRegularFile) plan.Files.Add(new CopyItem(item.FullName, folder, target, item.Name, item.Length));
            else plan.Skipped.Add($"{item.Name}: not a normal file");
        }

        foreach (var item in items)
        {
            if (item.Remote is not null) AddRemote(item.Remote, targetFolder);
            else
            {
                string path = Path.Combine(sourceFolder, item.Name);
                AddLocal(item.IsFolder ? new DirectoryInfo(path) : new FileInfo(path), targetFolder);
            }
        }
        return plan;
    }

    // Lists each destination folder once instead of asking about every file.
    private static HashSet<string> FindExisting(SftpClient? writer, CopyPlan plan, CancellationToken token)
    {
        var comparer = writer is null ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var existing = new HashSet<string>(comparer);
        foreach (var group in plan.Files.GroupBy(x => x.Folder, comparer))
        {
            token.ThrowIfCancellationRequested();
            HashSet<string> names;
            if (writer is null) names = Directory.Exists(group.Key) ? Directory.EnumerateFileSystemEntries(group.Key).Select(p => Path.GetFileName(p)).ToHashSet(comparer) : new(comparer);
            else names = writer.Exists(group.Key) ? writer.ListDirectory(group.Key).Select(x => x.Name).ToHashSet(comparer) : new(comparer);
            foreach (var file in group) if (names.Contains(file.Name)) existing.Add(file.Target);
        }
        return existing;
    }

    private int CopyAll(SftpClient? reader, SftpClient? writer, List<string> folders, List<CopyItem> files, HashSet<string> existing, List<string> failures, CancellationToken token)
    {
        foreach (string folder in folders)
        {
            token.ThrowIfCancellationRequested();
            try { if (writer is null) Directory.CreateDirectory(folder); else if (!writer.Exists(folder)) writer.CreateDirectory(folder); }
            catch (Exception e) { failures.Add($"{folder}: {e.Message}"); }
        }

        long total = Math.Max(1, files.Sum(x => x.Size)), done = 0;
        int copied = 0, number = 0;
        var lastUpdate = System.Diagnostics.Stopwatch.StartNew();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            number++;
            int current = number;
            void Show()
            {
                double percent = Math.Min(100, done * 100.0 / total);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || !_progress.IsVisible) return;
                    _progress.Value = percent;
                    _status.Text = $"Copying {current} of {files.Count}: {file.Name}  ({percent:0}%)";
                });
            }
            if (number == 1 || lastUpdate.ElapsedMilliseconds > 150) { lastUpdate.Restart(); Show(); }
            try
            {
                CopyOne(reader, writer, file, existing.Contains(file.Target), bytes =>
                {
                    token.ThrowIfCancellationRequested();
                    done += bytes;
                    if (lastUpdate.ElapsedMilliseconds > 150) { lastUpdate.Restart(); Show(); }
                });
                copied++;
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                failures.Add($"{file.Name}: {e.Message}");
                if (reader is { IsConnected: false } || writer is { IsConnected: false }) { failures.Add("The connection was lost, so the rest was not copied."); break; }
            }
        }
        return copied;
    }

    private static void CopyOne(SftpClient? reader, SftpClient? writer, CopyItem file, bool existed, Action<int> moved)
    {
        if (writer is not null)
        {
            using Stream input = reader is null ? File.OpenRead(file.Source) : reader.OpenRead(file.Source);
            try { writer.UploadFile(new CountingStream(input, moved), file.Target, true); }
            catch
            {
                // Do not leave half a file behind.
                if (!existed) try { writer.DeleteFile(file.Target); } catch { }
                throw;
            }
            return;
        }
        // Write to a temporary file first, so a failed copy never damages an existing one.
        string temp = file.Target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var output = File.Create(temp))
            {
                var counted = new CountingStream(output, moved);
                if (reader is not null) reader.DownloadFile(file.Source, counted);
                else { using var input = File.OpenRead(file.Source); input.CopyTo(counted); }
            }
            File.Move(temp, file.Target, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    // Reports how many bytes went through. The report can throw to cancel.
    private sealed class CountingStream(Stream inner, Action<int> moved) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override int Read(byte[] buffer, int offset, int count) { int read = inner.Read(buffer, offset, count); moved(read); return read; }
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); moved(count); }
    }

    private static string Join(Side side, string name) =>
        side.Client is null ? Path.Combine(side.Folder, name) : side.Folder.TrimEnd('/') + "/" + name;

    private static string Up(Side side)
    {
        if (side.Client is null) return side.Folder.Length == 0 ? side.Folder : Directory.GetParent(side.Folder)?.FullName ?? side.Folder;
        string trimmed = side.Folder.TrimEnd('/');
        int cut = trimmed.LastIndexOf('/');
        return cut <= 0 ? "/" : trimmed.Substring(0, cut);
    }

    private static SolidColorBrush Paint(string color) => new(Color.Parse(color));

    private static TextBlock Cell(string text, int column, bool right = false)
    {
        var cell = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Foreground = Paint("#8B95A7"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = right ? TextAlignment.Right : TextAlignment.Left
        };
        Grid.SetColumn(cell, column);
        return cell;
    }

    // Header with draggable dividers. Visible rows copy its column widths.
    private sealed class ColumnLayout
    {
        private readonly HashSet<Grid> _rows = new();
        public Grid Header { get; } = new() { ColumnDefinitions = new ColumnDefinitions(ColumnWidths), Margin = new Thickness(12, 4, 12, 4) };

        public ColumnLayout()
        {
            string[] names = { "Name", "Modified", "Type", "Size" };
            for (int i = 0; i < names.Length; i++)
            {
                var cell = Cell(names[i], i, i == 3);
                if (i == 0) cell.Margin = new Thickness(26, 0, 0, 0);
                Header.Children.Add(cell);
                if (i == 0) continue;
                var line = new Border { Width = 1, Background = Paint("#343C4B"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 1, 0, 1), IsHitTestVisible = false };
                var grip = new GridSplitter
                {
                    Width = 8,
                    MinWidth = 8,
                    Background = Brushes.Transparent,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    ResizeDirection = GridResizeDirection.Columns,
                    ResizeBehavior = GridResizeBehavior.PreviousAndCurrent
                };
                Grid.SetColumn(line, i);
                Grid.SetColumn(grip, i);
                Header.Children.Add(line);
                Header.Children.Add(grip);
            }
            foreach (var column in Header.ColumnDefinitions)
            {
                column.MinWidth = 40;
                column.PropertyChanged += (_, e) =>
                {
                    if (e.Property != ColumnDefinition.WidthProperty) return;
                    foreach (var row in _rows) Apply(row);
                };
            }
        }

        public void Track(Grid row)
        {
            Apply(row);
            row.AttachedToVisualTree += (_, _) => { _rows.Add(row); Apply(row); };
            row.DetachedFromVisualTree += (_, _) => _rows.Remove(row);
        }

        private void Apply(Grid row)
        {
            for (int i = 0; i < Header.ColumnDefinitions.Count; i++)
            {
                row.ColumnDefinitions[i].MinWidth = 40;
                row.ColumnDefinitions[i].Width = Header.ColumnDefinitions[i].Width;
            }
        }
    }

    private static ListBox MakeList(ObservableCollection<Entry> items)
    {
        var list = new ListBox { ItemsSource = items, Background = Brushes.Transparent, SelectionMode = SelectionMode.Multiple };
        var layout = new ColumnLayout();
        list.Tag = layout.Header;
        ScrollViewer.SetHorizontalScrollBarVisibility(list, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        list.Styles.Add(new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<ListBoxItem>(x))
        {
            Setters =
            {
                new Avalonia.Styling.Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch),
                new Avalonia.Styling.Setter(ListBoxItem.MarginProperty, new Thickness(0, 1)),
                new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(8, 5))
            }
        });
        list.ItemTemplate = new FuncDataTemplate<Entry>((entry, _) =>
        {
            if (entry is null) return new TextBlock();
            var shell = entry.IsFolder ? null : FileIcons.Get(entry.Name);
            string extension = Path.GetExtension(entry.Name);
            string type = entry.IsFolder ? "Folder"
                : extension.Length == 0 ? "File"
                : !string.IsNullOrEmpty(shell?.Type) ? shell.Value.Type
                : extension.TrimStart('.').ToUpperInvariant() + " File";
            Control icon;
            if (shell is not null) icon = new Image { Source = shell.Value.Icon, Width = 16, Height = 16 };
            else
            {
                var shape = new PathIcon { Data = Geometry.Parse(entry.IsFolder ? FolderIcon : FileIcon), Width = 14, Height = 14 };
                if (entry.IsFolder) shape.Foreground = Paint("#6EA8FE");
                icon = shape;
            }
            icon.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(icon, Dock.Left);
            var tick = new PathIcon { Data = Geometry.Parse("M1,8L2.5,6.5L6,10L13.5,2.5L15,4L6,13Z"), Width = 10, Height = 10, Foreground = Paint("#6EA8FE") };
            tick.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding("IsSelected")
            {
                RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(ListBoxItem) }
            });
            var box = new Border { Width = 16, Height = 16, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), BorderBrush = Paint("#5B6577"), Child = tick, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
            var checkArea = new Border { Tag = CheckArea, Background = Brushes.Transparent, Width = 26, Child = box };
            DockPanel.SetDock(checkArea, Dock.Left);
            var name = new DockPanel();
            name.Children.Add(checkArea);
            name.Children.Add(icon);
            name.Children.Add(new TextBlock { Text = entry.Name, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions(ColumnWidths) };
            row.Children.Add(name);
            row.Children.Add(Cell(entry.Modified.ToString("yyyy-MM-dd HH:mm"), 1));
            row.Children.Add(Cell(type, 2));
            row.Children.Add(Cell(entry.IsFolder ? "" : Readable(entry.Size), 3, true));
            layout.Track(row);
            return row;
        });
        return list;
    }

    private static string Readable(long bytes) =>
        bytes < 1024 ? $"{bytes} B" : bytes < 1048576 ? $"{bytes / 1024.0:0.#} KB" : bytes < 1073741824 ? $"{bytes / 1048576.0:0.#} MB" : $"{bytes / 1073741824.0:0.##} GB";

    private static Button Make(string label, string icon, Action action, bool primary = false)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(new PathIcon { Data = Geometry.Parse(icon), Width = 12, Height = 12 });
        if (label.Length > 0) content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button { Content = content, Padding = new Thickness(9, 5) };
        if (primary) button.Classes.Add("primary");
        button.Click += (_, _) => action();
        return button;
    }

    private static readonly Cursor CopyCursor = new(StandardCursorType.DragCopy);
    private static readonly Cursor NoDropCursor = new(StandardCursorType.No);
    private readonly TextBlock _ghostText = new() { FontSize = 12.5, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _ghost = new() { IsVisible = false, Opacity = 0.95, Padding = new Thickness(10, 6), CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), BorderBrush = Paint("#2F6FEB"), Background = Paint("#1F2633") };
    private Side? _dragFrom;
    private Entry? _dragEntry;
    private Point _dragStart;
    private bool _dragging;

    private Side Other(Side side) => ReferenceEquals(side, _first) ? _second : _first;

    private const string CheckArea = "check";
    private Entry? _clickOnly;

    private static List<Entry> Selected(Side side) => side.List.SelectedItems?.OfType<Entry>().ToList() ?? new();

    private static void SelectOnly(Side side, Entry entry)
    {
        side.List.SelectedItems?.Clear();
        side.List.SelectedItems?.Add(entry);
    }

    private void OnDragPressed(Side side, PointerPressedEventArgs e)
    {
        _dragEntry = null;
        _clickOnly = null;
        if (!side.Ready || !e.GetCurrentPoint(side.List).Properties.IsLeftButtonPressed) return;
        if ((e.Source as StyledElement)?.DataContext is not Entry entry) return;
        var selected = Selected(side);
        if (e.Source is Border { Tag: CheckArea })
        {
            // The checkbox adds or removes one item and leaves the others alone.
            e.Handled = true;
            if (selected.Contains(entry)) side.List.SelectedItems?.Remove(entry); else side.List.SelectedItems?.Add(entry);
            side.List.ContainerFromItem(entry)?.Focus();
            return;
        }
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (selected.Count > 1 && selected.Contains(entry))
        {
            // Keep the group for dragging. A plain click still ends up selecting only this item.
            e.Handled = true;
            _clickOnly = entry;
        }
        _dragFrom = side;
        _dragEntry = entry;
        _dragStart = e.GetPosition(View);
    }

    private void OnDragMoved(object? sender, PointerEventArgs e)
    {
        if (_dragFrom is not { } from || _dragEntry is not { } entry) return;
        if (!e.GetCurrentPoint(View).Properties.IsLeftButtonPressed) { EndDrag(); return; }
        var position = e.GetPosition(View);
        var target = Other(from);
        if (!_dragging)
        {
            // A small movement is still a normal click.
            if (Math.Abs(position.X - _dragStart.X) < 6 && Math.Abs(position.Y - _dragStart.Y) < 6) return;
            if (_busy || !target.Ready)
            {
                _status.Text = _busy ? "Please wait for the current operation to finish." : "Choose a host for the other side first.";
                EndDrag();
                return;
            }
            _dragging = true;
            if (!Selected(from).Contains(entry)) SelectOnly(from, entry);
            int dragged = Selected(from).Count; _ghostText.Text = dragged == 1 ? entry.Name : $"{dragged} items";
            _ghost.IsVisible = true;
            target.DropText.Text = "Drop to copy to " + target.Name;
            target.DropHint.IsVisible = true;
            e.Pointer.Capture(View);
        }
        Canvas.SetLeft(_ghost, position.X + 14);
        Canvas.SetTop(_ghost, position.Y + 10);
        bool over = IsOver(target, e);
        target.DropHint.Opacity = over ? 1 : 0.45;
        View.Cursor = over ? CopyCursor : NoDropCursor;
        e.Handled = true;
    }

    private void OnDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragging || _dragFrom is not { } from)
        {
            if (_clickOnly is { } only && _dragFrom is { } clicked) SelectOnly(clicked, only);
            _clickOnly = null;
            _dragEntry = null;
            return;
        }
        var target = Other(from);
        bool over = IsOver(target, e);
        EndDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
        if (over) _ = Run(() => Copy(from, target));
        else _status.Text = "Copy canceled.";
    }

    private static bool IsOver(Side side, PointerEventArgs e) => new Rect(side.Frame.Bounds.Size).Contains(e.GetPosition(side.Frame));

    private void EndDrag()
    {
        _dragging = false;
        _dragEntry = null;
        _dragFrom = null;
        _clickOnly = null;
        _ghost.IsVisible = false;
        _first.DropHint.IsVisible = false;
        _second.DropHint.IsVisible = false;
        View.Cursor = Cursor.Default;
    }

    private void ShowFileMenu(Side side, Side other, List<Entry> items)
    {
        if (!side.Ready) return;
        var menu = new MenuFlyout();
        void Add(string text, Func<Task> work, Key? key = null)
        {
            var item = new MenuItem { Header = new TextBlock { Text = text } };
            if (key is { } shortcut) item.InputGesture = new KeyGesture(shortcut);
            item.Click += (_, _) => _ = Run(work);
            menu.Items.Add(item);
        }
        var single = items.Count == 1 ? items[0] : null;
        if (items.Count > 0)
        {
            string amount = single is null ? $" {items.Count} items" : "";
            if (single is { IsFolder: true }) Add("Open", () => Load(side, Join(side, single.Name)));
            if (other.Ready) Add($"Copy{amount} to {other.Name}", () => Copy(side, other));
            if (single is not null) Add("Rename...", () => Rename(side, single), Key.F2);
            Add($"Delete{amount}...", () => Delete(side, items), Key.Delete);
            menu.Items.Add(new Separator());
        }
        Add("New folder...", () => NewFolder(side));
        if (items.Count < 2) Add("Copy path", () => CopyPath(single is null ? side.Folder : Join(side, single.Name)));
        if (items.Count < 2 && side.Client is null && OperatingSystem.IsWindows())
            Add("Show in File Explorer", () => { ShowInExplorer(side, single); return Task.CompletedTask; });
        Add("Refresh", () => Load(side, side.Folder), Key.F5);
        menu.ShowAt(side.List, true);
    }

    private async Task CopyPath(string path)
    {
        if (TopLevel.GetTopLevel(View)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(path);
        _status.Text = "Copied " + path;
    }

    private static void ShowInExplorer(Side side, Entry? entry)
    {
        string arguments = entry is null ? $"\"{side.Folder}\"" : $"/select,\"{Join(side, entry.Name)}\"";
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", arguments) { UseShellExecute = true });
    }

    private static string? NameProblem(Side side, string name)
    {
        if (name.Length == 0 || name is "." or "..") return "Enter a name.";
        if (name.Contains('/')) return "A name cannot contain /.";
        if (side.Client is null && (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.')))
            return "That name is not valid on this computer.";
        return null;
    }

    private static Task<bool> Exists(Side side, string path)
    {
        var client = side.Client;
        return Task.Run(() => client is null ? File.Exists(path) || Directory.Exists(path) : client.Exists(path));
    }

    private async Task Rename(Side side, Entry entry)
    {
        string? name = (await AskName("Rename", $"New name for {entry.Name}", entry.Name, "Rename"))?.Trim();
        if (name is null || name == entry.Name) return;
        if (NameProblem(side, name) is { } problem) { _status.Text = problem; return; }
        string source = Join(side, entry.Name);
        string target = Join(side, name);
        bool onlyCase = side.Client is null && name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase);
        if (!onlyCase && await Exists(side, target)) { _status.Text = $"{name} already exists."; return; }
        await Task.Run(() =>
        {
            if (entry.Remote is not null) entry.Remote.MoveTo(target);
            else if (entry.IsFolder) Directory.Move(source, target);
            else File.Move(source, target);
        });
        await Load(side, side.Folder);
        side.List.SelectedItem = side.Items.FirstOrDefault(i => i.Name == name);
        _status.Text = $"Renamed {entry.Name} to {name}";
    }

    private async Task NewFolder(Side side)
    {
        string? name = (await AskName("New folder", $"Folder name on {side.Name}", "New folder", "Create"))?.Trim();
        if (name is null) return;
        if (NameProblem(side, name) is { } problem) { _status.Text = problem; return; }
        string target = Join(side, name);
        if (await Exists(side, target)) { _status.Text = $"{name} already exists."; return; }
        var client = side.Client;
        await Task.Run(() => { if (client is null) Directory.CreateDirectory(target); else client.CreateDirectory(target); });
        await Load(side, side.Folder);
        side.List.SelectedItem = side.Items.FirstOrDefault(i => i.Name == name);
        _status.Text = $"Created {name}";
    }

    private async Task Delete(Side side, List<Entry> items)
    {
        if (items.Count == 0) return;
        string what = items.Count > 1 ? $"{items.Count} items" : items[0].Name;
        string question = (side.Client is null ? $"Move {what} to Recycle Bin?" : $"Delete {what} from {side.Name}?") + "\n" + side.Folder;
        if (!await ConfirmDelete(question)) { _status.Text = "Nothing was deleted."; return; }
        _status.Text = $"Deleting {what}...";
        var client = side.Client;
        string folder = side.Folder;
        var failures = await Task.Run(() =>
        {
            var failed = new List<string>();
            foreach (var item in items)
            {
                if (_disposed) break;
                try
                {
                    if (client is not null && item.Remote is not null) DeleteRemote(client, item.Remote);
                    else DeleteOnThisPc(Path.Combine(folder, item.Name), item.IsFolder);
                }
                catch (Exception e) { failed.Add($"{item.Name}: {e.Message}"); }
            }
            return failed;
        });
        if (_disposed) return;
        await Load(side, side.Folder);
        _status.Text = failures.Count == 0 ? $"Deleted {what} from {side.Name}" : $"{failures.Count} of {items.Count} could not be deleted completely";
        if (failures.Count > 0) await _owner.Alert("Some items were not deleted", string.Join("\n", failures.Take(12)));
    }

    // Links are removed as links. Folders behind them are never opened.
    private static void DeleteRemote(SftpClient client, ISftpFile item)
    {
        if (item.IsDirectory && !item.IsSymbolicLink)
            foreach (var child in client.ListDirectory(item.FullName).Where(c => c.Name is not "." and not "..").ToList())
                DeleteRemote(client, child);
        item.Delete();
    }

    private static void DeleteOnThisPc(string path, bool folder)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Deleting local files needs Windows for now.");
        var ui = Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs;
        var bin = Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin;
        if (folder) Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, ui, bin);
        else Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, ui, bin);
    }

    private async Task<string?> AskName(string title, string label, string value, string accept)
    {
        var dialog = new Window { Title = title, Width = 460, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var box = new TextBox { Text = value };
        box.PlaceholderText = "Enter a name";
        void Submit() { if (string.IsNullOrWhiteSpace(box.Text)) box.Focus(); else dialog.Close(box.Text); }
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Submit(); } };
        dialog.Opened += (_, _) =>
        {
            box.Focus();
            box.SelectionStart = 0;
            box.SelectionEnd = Path.GetFileNameWithoutExtension(value) is { Length: > 0 } stem ? stem.Length : value.Length;
        };
        var cancel = Make("Cancel", CrossIcon, () => dialog.Close(null));
        cancel.IsCancel = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Make(accept, "M1,8L2.5,6.5L6,10L13.5,2.5L15,4L6,13Z", Submit, true));
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        return await dialog.ShowDialog<string?>(_owner);
    }

    private async Task<bool> ConfirmDelete(string question)
    {
        var dialog = new Window { Title = "Delete?", Width = 500, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var delete = Make("Delete", "M6,1H10V3H14V5H2V3H6ZM3,6H13L12,15H4Z", () => dialog.Close(true));
        delete.Foreground = Paint("#FF7B72");
        var cancel = Make("Cancel", CrossIcon, () => dialog.Close(false));
        cancel.IsCancel = true;
        dialog.Opened += (_, _) => cancel.Focus(); // Enter must not delete by accident.
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(delete);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 14 };
        panel.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        return await dialog.ShowDialog<bool>(_owner);
    }

    // 0 = cancel, 1 = replace, 2 = skip the ones that exist
    private async Task<int> AskExisting(List<string> names, string place)
    {
        var dialog = new Window { Title = "Files already exist", Width = 500, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var cancel = Make("Cancel", CrossIcon, () => dialog.Close(0));
        cancel.IsCancel = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Make("Replace", UpIcon, () => dialog.Close(1), true));
        buttons.Children.Add(Make("Skip existing", RightIcon, () => dialog.Close(2)));
        buttons.Children.Add(cancel);
        string text = (names.Count == 1 ? $"1 file already exists on {place}:" : $"{names.Count} files already exist on {place}:")
            + "\n\n" + string.Join("\n", names.Take(10)) + (names.Count > 10 ? $"\n...and {names.Count - 10} more" : "");
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 14 };
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(buttons);
        dialog.Content = panel;
        return await dialog.ShowDialog<int>(_owner);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cancel?.Cancel();
        foreach (var side in new[] { _first, _second })
            try { side.Client?.Dispose(); side.Tunnel?.Dispose(); } catch { }
    }
}

#pragma warning disable CA1416 // This view is only created on Windows.
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using nssh.Models;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace nssh.Views;

// One Remote Desktop session in a tab. It uses the Remote Desktop control that comes with Windows.
public sealed class RdpPane : IDisposable
{
    private readonly SavedHost _host;
    private readonly Credential _credential;
    private readonly Action _touch;
    private readonly RdpWindow _window = new();
    private readonly TextBlock _text = new() { FontSize = 13, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 460 };
    private readonly StackPanel _message;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private RdpEvents? _events;
    private bool _trying, _connected, _disposed;
    private PixelSize _sent, _seen;
    private int _resizeTries;

    public Control View { get; }
    public TabItem? Tab { get; set; }
    public event Action<string>? Notice; public event Action? Finished;      // Signed out or closed normally.
    public event Action? Disconnected;  // Any end of the connection.

    public RdpPane(SavedHost host, Credential credential, Action touch)
    {
        _host = host; _credential = credential; _touch = touch;
        var again = new Button { Content = "Reconnect", Padding = new Thickness(12, 6), HorizontalAlignment = HorizontalAlignment.Center };
        again.Classes.Add("primary");
        again.Click += (_, _) =>
        {
            _message!.IsVisible = false;
            _window.IsVisible = true;
            Dispatcher.UIThread.Post(Connect, DispatcherPriority.Background);
        };
        _message = new StackPanel { Spacing = 14, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _message.Children.Add(_text);
        _message.Children.Add(again);
        var root = new Grid();
        root.Children.Add(_window);
        root.Children.Add(_message);
        View = root;
        _window.Created += () => { _events = null; Connect(); };
        _clock.Tick += (_, _) => Tick();
    }

    private double Scaling => TopLevel.GetTopLevel(_window)?.RenderScaling ?? 1;

    // The size in real pixels. Remote Desktop needs an even width.
    private PixelSize CurrentSize()
    {
        int width = (int)(_window.Bounds.Width * Scaling), height = (int)(_window.Bounds.Height * Scaling);
        return width < 200 || height < 200 ? new PixelSize(1280, 720) : new PixelSize(Math.Min(width, 8192) / 2 * 2, Math.Min(height, 8192));
    }

    private void Connect()
    {
        if (_disposed || _trying) return;
        if (_window.Client is not { } control) { Show("The Remote Desktop control in Windows could not be loaded."); return; }
        try
        {
            dynamic client = control;
            if ((int)client.Connected != 0) return;
            _events ??= RdpEvents.Listen(control);
            if (_events is not null) _events.Reason = 0;

            string user = _credential.UserName, domain = "";
            int slash = user.IndexOf('\\');
            if (slash > 0) { domain = user.Substring(0, slash); user = user.Substring(slash + 1); }

            _sent = _seen = CurrentSize();
            client.Server = _host.Address;
            client.Domain = domain;
            client.UserName = user;
            client.DesktopWidth = _sent.Width;
            client.DesktopHeight = _sent.Height;
            client.ColorDepth = 32;

            dynamic settings = client.AdvancedSettings9;
            settings.RDPPort = _host.Port;
            settings.EnableCredSspSupport = true; // Sign in before a session is created.
            settings.AuthenticationLevel = 2;     // Windows warns if the server cannot prove who it is.
            settings.RedirectDrives = false;
            settings.RedirectPrinters = false;
            settings.ClearTextPassword = _credential.Password;
            Optional(() => settings.RedirectClipboard = true);
            Optional(() => settings.SmartSizing = true);
            Optional(() => settings.EnableAutoReconnect = true);
            Optional(() => settings.GrabFocusOnConnect = true);

            _connected = false;
            _resizeTries = 0;
            client.Connect();
            _trying = true;
            _clock.Start();
        }
        catch (Exception e) { Show("Could not start Remote Desktop: " + e.Message); }
    }

    private static void Optional(Action set)
    {
        try { set(); } catch (Exception e) { System.Diagnostics.Debug.WriteLine("RDP setting failed: " + e.Message); }
    }

    private void Tick()
    {
        if (_disposed || !_trying || _window.Client is not { } control) return;
        dynamic client = control;
        int state;
        try { state = (int)client.Connected; } catch { return; }

        if (state == 0) { _trying = false; _clock.Stop(); End(client); return; }
        if (state != 1) return;
        if (!_connected)
        {
            _connected = true;
            if (Scaling != 1) _sent = default; // Send the display scaling once.
        }

        // Windows gets this input, not nssh, so report it here to stop auto lock while the session is in use.
        if (!View.IsEffectivelyVisible) return;
        if (TopLevel.GetTopLevel(View) is Window { IsActive: true } && Win.IdleMilliseconds() < 1500) _touch();

        // Resize the remote desktop once the window has stopped changing.
        var size = CurrentSize();
        if (size != _seen) { _seen = size; _resizeTries = 0; return; }
        if (size == _sent || _resizeTries >= 8) return;
        _resizeTries++;
        try
        {
            uint scale = (uint)Math.Clamp((int)Math.Round(Scaling * 100), 100, 500);
            client.UpdateSessionDisplaySettings((uint)size.Width, (uint)size.Height, (uint)size.Width, (uint)size.Height, 0u, scale, 100u);
            _sent = size;
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("RDP resize not ready: " + e.Message); }
    }

    private void End(dynamic client)
    {
        int reason = _events?.Reason ?? 0, extended = 0;
        string text = "";
        try { extended = (int)client.ExtendedDisconnectReason; } catch { }
        try { text = ((string)client.GetErrorDescription((uint)reason, (uint)extended) ?? "").Trim(); } catch { }
        Disconnected?.Invoke();
        // 1 and 2: closed by the user. 11 and 12: disconnected or signed out inside the session.
        if (_connected && (reason is 1 or 2 || extended is 11 or 12)) { Finished?.Invoke(); return; }
        Show(text.Length > 0 ? text : _connected ? "The Remote Desktop session ended." : $"Could not connect to {_host.Name}.");
    }

    // The session window covers everything drawn on top of it, so it is hidden while a message shows.
    private void Show(string text)
    {
        if (_disposed) return;
        _text.Text = text;
        _window.IsVisible = false;
        _message.IsVisible = true;
    }

    // Keyboard scan codes. 0x100 marks an extended key, such as the Windows key. No keys means a separator.
    public static readonly (string Name, int[] Keys)[] KeyMenu =
    {
        ("Ctrl + Alt + Del", new[] { 0x1D, 0x38, 0x153 }),
        ("Start menu", new[] { 0x1D, 0x01 }),
        ("Task Manager", new[] { 0x1D, 0x2A, 0x01 }),
        ("Switch window (Alt + Tab)", new[] { 0x38, 0x0F }),
        ("Close window (Alt + F4)", new[] { 0x38, 0x3E }),
        ("", Array.Empty<int>()),
        ("Run (Win + R)", new[] { 0x15B, 0x13 }),
        ("File Explorer (Win + E)", new[] { 0x15B, 0x12 }),
        ("Show desktop (Win + D)", new[] { 0x15B, 0x20 }),
        ("Admin menu (Win + X)", new[] { 0x15B, 0x2D }),
        ("Lock (Win + L)", new[] { 0x15B, 0x26 })
    };

    public void SendKeys(int[] keys)
    {
        if (_disposed || !_connected || !_trying) { Notice?.Invoke("Keys not sent: the session is not connected."); return; }
        _touch();
        Focus();
        // Give the session a moment to take the keyboard back from the menu.
        DispatcherTimer.RunOnce(() => Press(keys), TimeSpan.FromMilliseconds(300));
    }

    private void Press(int[] keys)
    {
        if (_disposed || !_trying) return;
        try
        {
            if (_window.Client is not IRdpKeys target) { Notice?.Invoke("Keys not sent: this version of Windows does not support it."); return; }
            int result = 0;
            // Hold the keys down in order, then let go in reverse.
            result = Math.Min(Send(target, keys, false), Send(target, keys, true));
            if (result < 0) Notice?.Invoke($"Windows did not accept the keys (0x{result:X8}).");
        }
        catch (Exception e) { Notice?.Invoke("Keys not sent: " + e.Message); }
    }

    // All keys go in one call, so the session cannot let go of Ctrl, Alt or Shift in between.
    private static int Send(IRdpKeys target, int[] keys, bool up)
    {
        var data = (int[])keys.Clone();
        if (up) Array.Reverse(data);
        var flags = new short[data.Length];
        Array.Fill(flags, (short)(up ? -1 : 0));
        return target.SendKeys(data.Length, ref flags[0], ref data[0]);
    }

    public void Focus()
    {
        if (_disposed || !_connected) return;
        Dispatcher.UIThread.Post(() => { if (!_disposed && _window.Hwnd != IntPtr.Zero) Win.SetFocus(_window.Hwnd); }, DispatcherPriority.Background);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clock.Stop();
        _events?.Stop();
        if (_window.Client is not { } control) return;
        try
        {
            dynamic client = control;
            if ((int)client.Connected != 0) client.Disconnect();
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("RDP disconnect failed: " + e.Message); }
    }

    // Hosts the Windows control inside the Avalonia window.
    private sealed class RdpWindow : NativeControlHost
    {
        // Remote Desktop client 10, then 9.
        private static readonly string[] Controls = { "{A0C63C30-F08D-4AB4-907C-34905D770C7D}", "{8B918B82-7985-4C24-89DF-C33AD2BBFBCD}" };
        private const uint Style = 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000; // child, visible, clip siblings, clip children

        public object? Client { get; private set; }
        public IntPtr Hwnd { get; private set; }
        public event Action? Created;

        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            Client = null;
            Hwnd = IntPtr.Zero;
            try
            {
                Win.AtlAxWinInit();
                foreach (string id in Controls)
                {
                    IntPtr window = Win.CreateWindowEx(0, "AtlAxWin", id, Style, 0, 0, 800, 600, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    if (window == IntPtr.Zero) continue;
                    if (Win.AtlAxGetControl(window, out IntPtr unknown) == 0 && unknown != IntPtr.Zero)
                    {
                        try { Client = Marshal.GetObjectForIUnknown(unknown); }
                        finally { Marshal.Release(unknown); }
                        Hwnd = window;
                        break;
                    }
                    Win.DestroyWindow(window);
                }
            }
            catch (Exception e) { System.Diagnostics.Debug.WriteLine("RDP control failed: " + e.Message); }
            if (Hwnd == IntPtr.Zero) Hwnd = Win.CreateWindowEx(0, "STATIC", "", Style, 0, 0, 10, 10, parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            // Connect after layout, when the size is known.
            Dispatcher.UIThread.Post(() => Created?.Invoke(), DispatcherPriority.Background);
            return new PlatformHandle(Hwnd, "HWND");
        }

        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            Client = null;
            Hwnd = IntPtr.Zero;
            Win.DestroyWindow(control.Handle);
        }
    }

    private static class Win
    {
        [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
        [DllImport("user32.dll")] public static extern IntPtr SetFocus(IntPtr window);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW", SetLastError = true)]
        public static extern IntPtr CreateWindowEx(uint extendedStyle, string className, string text, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr data);
        [DllImport("atl.dll")] public static extern bool AtlAxWinInit();
        [DllImport("atl.dll")] public static extern int AtlAxGetControl(IntPtr window, out IntPtr unknown);

        public static uint IdleMilliseconds()
        {
            var info = new LastInput { Size = 8 };
            return GetLastInputInfo(ref info) ? unchecked((uint)Environment.TickCount - info.Time) : uint.MaxValue;
        }
    }
}

// Part of the Windows Remote Desktop control. The order matters, so the unused entries must stay.
[ComImport, Guid("2F079C4C-87B2-4AFD-97AB-20CDB43038AE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IRdpKeys
{
    void Unused1(); void Unused2(); void Unused3(); void Unused4(); void Unused5();
    void Unused6(); void Unused7(); void Unused8(); void Unused9(); void Unused10();
    void NotifyRedirectDeviceChange(IntPtr wParam, IntPtr lParam);
    [PreserveSig] int SendKeys(int count, ref short keyUp, ref int keyData);
}

[ComVisible(true), Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IRdpEvents
{
    [DispId(4)] void OnDisconnected(int reason);
}

// Receives the reason when a session ends.
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class RdpEvents : IRdpEvents
{
    private ComTypes.IConnectionPoint? _point;
    private int _cookie;
    internal int Reason { get; set; }

    internal static RdpEvents? Listen(object control)
    {
        try
        {
            var events = new RdpEvents();
            var id = typeof(IRdpEvents).GUID;
            ((ComTypes.IConnectionPointContainer)control).FindConnectionPoint(ref id, out var point);
            if (point is null) return null;
            point.Advise(events, out events._cookie);
            events._point = point;
            return events;
        }
        catch (Exception e) { System.Diagnostics.Debug.WriteLine("RDP events not available: " + e.Message); return null; }
    }

    internal void Stop()
    {
        try { _point?.Unadvise(_cookie); } catch { }
        _point = null;
    }

    public void OnDisconnected(int reason) => Reason = reason;
}
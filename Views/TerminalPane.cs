using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using nssh.Services;

namespace nssh.Views;

public sealed class TerminalPane : IDisposable
{
    private readonly ITerminalSession _session;
    private readonly Action _touch;
    private readonly NativeWebView _web = new();

    private readonly TextBlock _state = new()
    {
        Text = "Starting terminal...",
        Foreground = Brushes.White
    };

    private readonly Queue<string> _pending = new();
    private readonly StringBuilder _history = new();

    private bool _ready;
    private bool _disposed;
    private bool _started;
    private int _generation;

    public Action? PastePassword { get; private set; }

    public event Action<string>? Notice;
    private string _password = "";
    private string _userName = "";
    private DateTime _passwordRequested;

    public void SetPassword(string password, string userName)
    {
        _password = password;
        _userName = userName;
        PastePassword = () =>
        {
            if (_disposed) return;
            _touch();
            if (!_ready) return;
            // The page checks for a password prompt and answers with a "password" message.
            _passwordRequested = DateTime.UtcNow;
            _ = _web.InvokeScript("window.nsshCheckPassword();");
            _web.Focus();
            Focus();
        };
    }

    public nssh.Models.SavedHost? Host { get; set; }

    // Types the command and presses Enter.
    public void SendCommand(string command)
    {
        if (_disposed || command.Length == 0) return;
        _touch();
        _session.Send(command.Replace("\r\n", "\r").Replace('\n', '\r').TrimEnd('\r') + "\r");
        _web.Focus();
        Focus();
    }

    private async Task PasteClipboardAsync()
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(View)?.Clipboard;
            if (clipboard is null) return;
            string? text = await clipboard.TryGetTextAsync();
            if (_disposed || !_ready || string.IsNullOrEmpty(text)) return;
            await _web.InvokeScript("window.nsshPaste(" + JsonSerializer.Serialize(text) + ");");
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Paste failed: " + ex.Message); }
    }

    private const int MaxHistory = 1024 * 1024;

    public TabItem? Tab { get; set; }
    public Control View { get; }

    public TerminalPane(
        ITerminalSession session,
        string title,
        Action touch)
    {
        _session = session;
        _touch = touch;

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*")
        };

        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(5)
        };

        toolbar.Children.Add(_state);
        root.Children.Add(toolbar);

        Grid.SetRow(_web, 1);
        root.Children.Add(_web);

        View = root;

        _session.Output += text =>
            Dispatcher.UIThread.Post(() => Write(text));

        _session.Ended += text =>
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;

                _state.Text = text; _state.IsVisible = true; toolbar.IsVisible = true;
                Write("\r\n[" + text + "]\r\n");
            });

        _web.EnvironmentRequested += (_, e) =>
        {
            if (e is WindowsWebView2EnvironmentRequestedEventArgs options)
                options.UserDataFolder = Directory.CreateDirectory(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "nssh",
                    Environment.IsPrivilegedProcess ? "WebView2-admin" : "WebView2")).FullName;
        };

        _web.WebMessageReceived += (_, e) =>
        {
            if (_disposed) return;

            try
            {
                using var json = JsonDocument.Parse(e.Body ?? "{}");

                var rootElement = json.RootElement;

                string type =
                    rootElement.GetProperty("type").GetString() ?? "";

                if (type == "ready")
                {
                    _ready = true;

                    _state.Text = "Terminal ready"; _state.IsVisible = false; toolbar.IsVisible = false;

                    RestoreHistory();
                    Flush();
                    Focus();
                }
                else if (type == "input")
                {
                    _touch();

                    string input =
                        rootElement.GetProperty("data").GetString() ?? "";

                    _session.Send(input);
                }
                else if (type == "copy")
                {
                    _touch();
                    string selected = rootElement.GetProperty("data").GetString() ?? "";
                    var clipboard = TopLevel.GetTopLevel(View)?.Clipboard;
                    if (selected.Length > 0 && clipboard is not null) _ = clipboard.SetTextAsync(selected);
                }
                else if (type == "password")
                {
                    // Only a click made in the last 2 seconds may send the password.
                    bool requested = DateTime.UtcNow - _passwordRequested < TimeSpan.FromSeconds(2);
                    _passwordRequested = default;
                    if (!requested) return;
                    bool prompt = rootElement.GetProperty("prompt").GetBoolean();
                    string user = rootElement.GetProperty("user").GetString() ?? "";
                    if (!prompt) Notice?.Invoke("Password not sent: the terminal is not at a password prompt for this host.");
                    else if (user.Length > 0 && user != _userName) Notice?.Invoke($"Password not sent: the prompt is for {user}, but the saved user is {_userName}.");
                    else { _session.Send(_password + "\r"); Notice?.Invoke("Password sent."); }
                }
                else if (type == "paste")
                {
                    _touch();
                    _ = PasteClipboardAsync();
                }
                else if (type == "resize")
                {
                    int cols =
                        rootElement.GetProperty("cols").GetInt32();

                    int rows =
                        rootElement.GetProperty("rows").GetInt32();

                    if (cols > 1 && rows > 0)
                        _session.Resize(cols, rows);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    "Terminal message error: " + ex.Message);
            }
        };

        _web.NavigationStarted += (_, _) =>
        {
            _ready = false;
            _generation++;
        };
    }

    public async Task StartAsync()
    {
        if (_started) return;

        _started = true;

        _web.NavigateToString(Html());

        await _session.StartAsync();
    }

    public void Focus()
    {
        if (_disposed || !_ready) return;

        Dispatcher.UIThread.Post(async () =>
        {
            if (_disposed || !_ready) return;

            try
            {
                await _web.InvokeScript(
                    "window.nsshFocus && window.nsshFocus();");
            }
            catch
            {
            }
        }, DispatcherPriority.Background);
    }

    public void Refresh()
    {
        if (_disposed || !_ready) return;

        Dispatcher.UIThread.Post(async () =>
        {
            if (_disposed || !_ready) return;

            try
            {
                await _web.InvokeScript(
                    "window.nsshRefresh && window.nsshRefresh();");
            }
            catch
            {
            }
        }, DispatcherPriority.Background);
    }

    public static int FontSize { get; set; } = 14;

    public void ApplyFontSize()
    {
        if (_disposed || !_ready) return;
        _ = _web.InvokeScript("window.nsshFontSize(" + FontSize + ");");
    }

    private static string Asset(string name)
    {
        using var stream = AssetLoader.Open(
            new Uri($"avares://nssh/Assets/Terminal/{name}"));

        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }

    private static string Html()
    {
        string html = """
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; font-src data:">
<style>
html, body, #terminal {
    margin: 0;
    padding: 0;
    width: 100%;
    height: 100%;
    overflow: hidden;
    background: #101218;
}

__XTERM_CSS__
</style>
</head>
<body>
<div id="terminal"></div>

<script>
__XTERM_JS__
</script>

<script>
__FIT_JS__
</script>

<script>
(function () {
    const term = new Terminal({
        cursorBlink: true,
        fontSize: 14,
        scrollback: 5000,
        fontFamily: "Consolas, monospace",
        theme: {
            background: "#101218",
            foreground: "#e6edf3",
            cursor: "#00ff88"
        }
    });

    const fit = new FitAddon.FitAddon();

    term.loadAddon(fit);

    const element = document.getElementById("terminal");

    term.open(element);

    function send(message) {
        if (typeof invokeCSharpAction === "function") {
            invokeCSharpAction(JSON.stringify(message));
        }
    }

    term.onData(data => {
        send({
            type: "input",
            data: data
        });
    });

    let lastCols = 0;
    let lastRows = 0;

    function resize() {
        if (element.clientWidth < 10 ||
            element.clientHeight < 10) {
            return;
        }

        try {
            fit.fit();

            if (term.cols !== lastCols ||
                term.rows !== lastRows) {

                lastCols = term.cols;
                lastRows = term.rows;

                send({
                    type: "resize",
                    cols: term.cols,
                    rows: term.rows
                });
            }
        } catch (error) {
            console.error(error);
        }
    }

    document.addEventListener("mousedown", e => {
        if (e.button === 2) { e.preventDefault(); e.stopPropagation(); }
    }, true);

    document.addEventListener("contextmenu", e => {
        e.preventDefault();
        e.stopPropagation();
        send({ type: "paste" });
    }, true);

    document.addEventListener("mouseup", e => {
        if (e.button !== 0) return;
        setTimeout(() => {
            if (term.hasSelection()) {
                send({ type: "copy", data: term.getSelection() });
            }
        }, 0);
    });

    window.nsshCheckPassword = function () {
        // Wait until all received output is on screen, then read the cursor's line.
        term.write("", () => {
            const buffer = term.buffer.active;
            const line = buffer.getLine(buffer.baseY + buffer.cursorY);
            const text = line ? line.translateToString(true).trimEnd() : "";
            // The whole line must be a prompt. "user@server's password:" is left out on purpose.
            const sudo = /^\[sudo(?:: [^\]]*)?\] password(?: for ([^:]+))?:$/i;
            const general = /^(?:(?:\(?current\)?|old|enter|new|enter new|retype|retype new|re-enter new|repeat new|confirm|confirm new|verify) )?(?:unix )?password(?: for ([^:]+))?:$/i;
            const match = sudo.exec(text) || general.exec(text);
            send({
                type: "password",
                prompt: !!match && buffer.cursorX >= text.length,
                user: match && match[1] ? match[1] : ""
            });
        });
    };

    window.nsshPaste = function (text) {
        term.paste(text);
        term.focus();
    };

    window.nsshWrite = function (text) {
        term.write(text);
    };

    window.nsshRestore = function (text) {
        term.reset();
        term.write(text);
    };

    window.nsshFontSize = function (size) {
        term.options.fontSize = size;
        resize();
    };

    window.nsshFocus = function () {
        term.focus();
    };

    window.nsshRefresh = function () {
        resize();
        term.refresh(0, term.rows - 1);
        term.focus();
    };

    const observer = new ResizeObserver(() => {
        resize();
    });

    observer.observe(element);

    window.addEventListener("resize", resize);

    window.addEventListener("focus", () => {
        term.focus();
    });

    document.addEventListener("visibilitychange", () => {
        if (!document.hidden) {
            setTimeout(() => {
                resize();
                term.refresh(0, term.rows - 1);
                term.focus();
            }, 50);
        }
    });

    resize();
    term.focus();

    send({ type: "ready" });
})();
</script>
</body>
</html>
""";

        return html
            .Replace("fontSize: 14", "fontSize: " + FontSize)
            .Replace("__XTERM_CSS__", Asset("xterm.css") + Asset("nssh-custom.css"))
            .Replace("__XTERM_JS__", Asset("xterm.js"))
            .Replace("__FIT_JS__", Asset("addon-fit.js"));
    }

    private void Write(string text)
    {
        if (_disposed) return;

        _history.Append(text);

        if (_history.Length > MaxHistory)
        {
            _history.Remove(
                0,
                _history.Length - MaxHistory);
        }

        _pending.Enqueue(text);

        Flush();
    }

    private void RestoreHistory()
    {
        if (!_ready || _disposed) return;

        string history = _history.ToString();

        _pending.Clear();

        if (history.Length == 0) return;

        _ = _web.InvokeScript(
            "window.nsshRestore(" +
            JsonSerializer.Serialize(history) +
            ");");
    }

    private bool _flushQueued;

    // Collects output for a moment and sends it to the page in one call.
    private void Flush()
    {
        if (!_ready || _disposed || _flushQueued || _pending.Count == 0) return;
        _flushQueued = true;
        DispatcherTimer.RunOnce(() =>
        {
            _flushQueued = false;
            if (!_ready || _disposed || _pending.Count == 0) return;
            string text = string.Concat(_pending);
            _pending.Clear();
            _ = _web.InvokeScript("window.nsshWrite(" + JsonSerializer.Serialize(text) + ");");
        }, TimeSpan.FromMilliseconds(8), DispatcherPriority.Default);
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _ready = false;

        _session.Dispose();
        _password = "";
        _userName = "";
        PastePassword = null;
        Host = null;

        _pending.Clear();
        _history.Clear();
    }
}
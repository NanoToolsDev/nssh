using Avalonia.Interactivity;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using nssh.Views;

namespace nssh;

public partial class App : Application
{
    public override void Initialize()
    {
        System.Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "FF101218");
        AvaloniaXamlLoader.Load(this);
        var icon = new Avalonia.Controls.WindowIcon(
            Avalonia.Platform.AssetLoader.Open(new System.Uri("avares://nssh/Assets/nssh.ico")));
        Avalonia.Controls.Window.WindowOpenedEvent.AddClassHandler<Avalonia.Controls.Window>((window, _) => window.Icon = icon);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
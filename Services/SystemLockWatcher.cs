using System.Runtime.Versioning;
using Microsoft.Win32;

namespace nssh.Services;

// Reports when the computer is locked or goes to sleep. Does nothing on other systems yet.
public sealed class SystemLockWatcher : IDisposable
{
    public event Action? Locked;

    public SystemLockWatcher()
    {
        if (!OperatingSystem.IsWindows()) return;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    [SupportedOSPlatform("windows")]
    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) Locked?.Invoke();
    }

    [SupportedOSPlatform("windows")]
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) Locked?.Invoke();
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) return;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }
}

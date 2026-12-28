using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace nssh.Services;

// Reports changes to network adapters and addresses, and on Windows also to routes.
// A split tunnel VPN can change only the routes.
public sealed class NetworkWatcher : IDisposable
{
    private readonly RouteCallback _callback; // Kept in a field so it is not collected while Windows uses it.
    private IntPtr _handle;
    public event Action? Changed;

    public NetworkWatcher()
    {
        _callback = OnRouteChanged;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        if (OperatingSystem.IsWindows() && NotifyRouteChange2(0, _callback, IntPtr.Zero, false, out _handle) != 0) _handle = IntPtr.Zero;
    }

    private void OnAddressChanged(object? sender, EventArgs e) => Changed?.Invoke();

    private void OnRouteChanged(IntPtr context, IntPtr row, int type)
    {
        if (type is 1 or 2) Changed?.Invoke(); // 1 = route added, 2 = route removed
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        if (_handle != IntPtr.Zero) { CancelMibChangeNotify2(_handle); _handle = IntPtr.Zero; }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RouteCallback(IntPtr context, IntPtr row, int type);
    [DllImport("iphlpapi.dll")]
    private static extern int NotifyRouteChange2(ushort family, RouteCallback callback, IntPtr context, [MarshalAs(UnmanagedType.U1)] bool initial, out IntPtr handle);
    [DllImport("iphlpapi.dll")]
    private static extern int CancelMibChangeNotify2(IntPtr handle);
}

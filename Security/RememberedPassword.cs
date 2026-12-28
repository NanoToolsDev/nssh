using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace nssh.Security;

// Stores the vault password encrypted with Windows DPAPI for the current user only.
internal static class RememberedPassword
{
    private const string KeyPath = @"Software\nssh";

    public static void Save(string vaultPath, string password)
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] plain = Encoding.UTF8.GetBytes(password);
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
            key.SetValue("Secret", Transform(plain, true), RegistryValueKind.Binary);
            key.SetValue("VaultPath", Path.GetFullPath(vaultPath), RegistryValueKind.String);
        }
        finally { Array.Clear(plain); }
    }

    public static string? TryGet(string? vaultPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(vaultPath)) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key?.GetValue("VaultPath") is not string saved || key.GetValue("Secret") is not byte[] secret) return null;
            if (!string.Equals(saved, Path.GetFullPath(vaultPath), StringComparison.OrdinalIgnoreCase)) return null;
            byte[] plain = Transform(secret, false);
            try { return Encoding.UTF8.GetString(plain); }
            finally { Array.Clear(plain); }
        }
        catch { return null; }
    }

    public static void Clear()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, true);
        key?.DeleteValue("Secret", false);
        key?.DeleteValue("VaultPath", false);
    }

    private static byte[] Transform(byte[] data, bool protect)
    {
        var input = new Blob { Length = data.Length, Data = Marshal.AllocHGlobal(data.Length) };
        var output = new Blob();
        try
        {
            Marshal.Copy(data, 0, input.Data, data.Length);
            bool ok = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, output.Length);
            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}
using Microsoft.Win32;

namespace DynIsland;

public static class StartupHelper
{
    private const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "DynIsland";

    // The registry is authoritative, including for installations of older versions.
    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return key?.GetValue(Name) is string { Length: > 0 };
        }
        catch { return false; }
    }

    public static bool SetEnabled(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key, true);
            if (key == null) return false;
            if (on)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe) ||
                    string.Equals(System.IO.Path.GetFileName(exe), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                    return false;
                key.SetValue(Name, $"\"{exe}\" --hidden");
            }
            else key.DeleteValue(Name, false);
            return true;
        }
        catch { return false; }
    }
}

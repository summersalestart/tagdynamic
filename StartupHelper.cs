using Microsoft.Win32;

namespace tag;

public static class StartupHelper
{
    private const string Key = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "tag";
    // Pre-rebrand entry name; still present on machines that installed before
    // the rename, and never cleaned up by later builds.
    private const string LegacyName = "DynIsland";

    public static void SetEnabled(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key, true);
            if (k == null) return;
            k.DeleteValue(LegacyName, false);
            if (on)
            {
                string exe = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (!string.IsNullOrEmpty(exe)) k.SetValue(Name, $"\"{exe}\" --hidden");
            }
            else k.DeleteValue(Name, false);
        }
        catch { }
    }
}

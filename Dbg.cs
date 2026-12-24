using System.IO;

namespace tag;

/// <summary>Tiny capped file log for diagnosing notification capture.
/// %AppData%\tag\notif-debug.log</summary>
public static class Dbg
{
    private static readonly string P = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "tag", "notif-debug.log");

    public static string LogPath => P;

    private static readonly object logLock = new();

    public static void Log(string m)
    {
        try
        {
            // PromptServer logs from several request threads at once; unlocked
            // appends to the same file silently drop lines.
            lock (logLock)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(P)!);
                if (File.Exists(P) && new FileInfo(P).Length > 200 * 1024)
                    File.WriteAllText(P, "");
                File.AppendAllText(P, $"[{DateTime.Now:HH:mm:ss.fff}] {m}\n");
            }
        }
        catch { }
    }
}

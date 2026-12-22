using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DynIsland;

internal sealed partial class TimedLyrics
{
    private readonly List<(long Time, string Text)> lines = [];

    [GeneratedRegex(@"\[[0-9]{1,3}:[0-5][0-9](?:[.:][0-9]{1,3})?\]")]
    private static partial Regex Timestamp();

    public TimedLyrics(string lrc)
    {
        bool sorted = true;
        foreach (var line in lrc.AsSpan().EnumerateLines())
        {
            int first = lines.Count;
            int end = 0;
            foreach (var stamp in Timestamp().EnumerateMatches(line))
            {
                var time = line.Slice(stamp.Index + 1, stamp.Length - 2);
                int colon = time.IndexOf(':');
                long ms = int.Parse(time[..colon]) * 60000 + int.Parse(time.Slice(colon + 1, 2)) * 1000;
                if (time.Length > colon + 3)
                {
                    var fraction = time[(colon + 4)..];
                    ms += int.Parse(fraction) * (fraction.Length switch { 1 => 100, 2 => 10, _ => 1 });
                }
                if (lines.Count > 0 && ms < lines[^1].Time) sorted = false;
                lines.Add((ms, ""));
                end = stamp.Index + stamp.Length;
            }
            if (end == 0) continue;
            string text = line[end..].Trim().ToString();
            for (int i = first; i < lines.Count; i++) lines[i] = (lines[i].Time, text);
        }
        if (!sorted) lines.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    public bool Available => lines.Count > 0;

    public string At(TimeSpan position)
    {
        int low = 0, high = lines.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (lines[mid].Time <= position.TotalMilliseconds) low = mid + 1;
            else high = mid;
        }
        return low == 0 ? "" : lines[low - 1].Text;
    }
}

internal static class OnlineServices
{
    public const string Releases = "https://github.com/SyncronyGit/tagdynamic/releases";
    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(10),
        MaxResponseContentBufferSize = 1024 * 1024,
        DefaultRequestHeaders = { { "User-Agent", "DynIsland/1.1 (+https://github.com/SyncronyGit/tagdynamic)" } }
    };

    public static async Task<TimedLyrics?> LyricsAsync(string artist, string title, TimeSpan duration, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) return null;
        string url = $"https://lrclib.net/api/search?artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}";
        using var data = JsonDocument.Parse(await Client.GetByteArrayAsync(url, token).ConfigureAwait(false));
        TimedLyrics? best = null;
        double distance = double.MaxValue;
        foreach (var song in data.RootElement.EnumerateArray())
        {
            if (!song.TryGetProperty("syncedLyrics", out var value) || value.ValueKind != JsonValueKind.String) continue;
            double delta = duration > TimeSpan.Zero ? Math.Abs(song.GetProperty("duration").GetDouble() - duration.TotalSeconds) : 0;
            if (delta >= distance || delta > 6) continue;
            token.ThrowIfCancellationRequested();
            var lyrics = new TimedLyrics(value.GetString()!);
            if (!lyrics.Available) continue;
            best = lyrics;
            distance = delta;
            if (distance == 0) break;
        }
        return best;
    }

    public static bool IsNewer(string? tag, Version current)
    {
        if (!Version.TryParse(tag?.TrimStart('v', 'V'), out var version)) return false;
        static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        return Normalize(version) > Normalize(current);
    }

    public static async Task<(string message, bool newer)> CheckAsync(CancellationToken token)
    {
        try
        {
            using var res = await Client.GetAsync("https://api.github.com/repos/SyncronyGit/tagdynamic/releases/latest", token);
            if (res.StatusCode == HttpStatusCode.NotFound) return ("No published release found.", false);
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(token));
            string? tag = doc.RootElement.GetProperty("tag_name").GetString();
            var version = typeof(OnlineServices).Assembly.GetName().Version!;
            return IsNewer(tag, version) ? ($"Version {tag} available", true) : ($"Latest release · {tag}", false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return ("Could not check GitHub. Try again later.", false); }
    }
}

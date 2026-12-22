using System.Net.Http;
using System.Text.Json;

namespace DynIsland;

public record WeatherInfo(double TempC, string Condition, string Icon, string Place);

public static class WeatherCodes
{
    public static (string label, string glyph) Map(int code) => code switch
    {
        0 => ("Clear", "\u2600"),
        1 => ("Mostly Clear", "\u263C"),
        2 => ("Partly Cloudy", "\u26C5"),
        3 => ("Cloudy", "\u2601"),
        45 or 48 => ("Fog", "\u2591"),
        51 or 53 or 55 => ("Drizzle", "\u2614"),
        56 or 57 => ("Freezing Drizzle", "\u2614"),
        61 => ("Light Rain", "\u2614"),
        63 => ("Rain", "\u2614"),
        65 => ("Heavy Rain", "\u2614"),
        66 or 67 => ("Freezing Rain", "\u2614"),
        71 or 73 or 75 or 77 => ("Snow", "\u2744"),
        80 or 81 or 82 => ("Showers", "\u2614"),
        85 or 86 => ("Snow Showers", "\u2744"),
        95 => ("Thunderstorm", "\u26A1"),
        96 or 99 => ("Storm + Hail", "\u26A1"),
        _ => ("—", "\u2601"),
    };
}

public sealed class WeatherService : IDisposable
{
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly HttpClient http;
    private CancellationTokenSource? refresh;
    private record Request(bool Auto, string Place, double Lat, double Lon, int Minutes);
    private Request? active;

    public WeatherService() : this(SharedClient) { }
    internal WeatherService(HttpClient client) => http = client;

    public event Action<WeatherInfo>? Updated;
    public WeatherInfo? Last { get; private set; }

    // Called on the UI thread. A units or appearance change can reuse the current reading.
    public void ApplySettings(AppSettings settings)
    {
        if (!settings.IslandEnabled || !settings.ShowWeather)
        {
            Stop();
            return;
        }

        var request = new Request(settings.AutoLocation, settings.ManualLocation,
            settings.ManualLat, settings.ManualLon, Math.Clamp(settings.WeatherRefreshMinutes, 5, 180));
        if (active == request) return;
        Stop();
        active = request;
        refresh = new CancellationTokenSource();
        _ = RunAsync(request, refresh.Token);
    }

    private void Stop()
    {
        refresh?.Cancel();
        refresh?.Dispose();
        refresh = null;
        active = null;
        Last = null;
    }

    public void Dispose() => Stop();

    private async Task RunAsync(Request request, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var reading = await FetchAsync(request, token);
                if (token.IsCancellationRequested) return;
                Last = reading;
                Updated?.Invoke(reading);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException
                or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // A transient failure keeps the last reading for this location.
            }
            try { await Task.Delay(TimeSpan.FromMinutes(request.Minutes), token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<WeatherInfo> FetchAsync(Request request, CancellationToken token)
    {
        var (lat, lon, place) = await ResolveLocationAsync(request, token);
        var url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={lat:F3}&longitude={lon:F3}&current=temperature_2m,weather_code&timezone=auto");
        using var doc = JsonDocument.Parse(await http.GetStringAsync(url, token));
        var cur = doc.RootElement.GetProperty("current");
        double t = cur.GetProperty("temperature_2m").GetDouble();
        var (label, glyph) = WeatherCodes.Map(cur.GetProperty("weather_code").GetInt32());
        return new WeatherInfo(t, label, glyph, place);
    }

    private async Task<(double lat, double lon, string place)> ResolveLocationAsync(Request request, CancellationToken token)
    {
        if (!request.Auto)
        {
            if (request.Lat is >= -90 and <= 90 && request.Lon is >= -180 and <= 180)
                return (request.Lat, request.Lon, request.Place);
            if (string.IsNullOrWhiteSpace(request.Place)) throw new InvalidOperationException("Missing location");

            // A failed city lookup must never trigger an automatic IP lookup.
            var url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(request.Place)}&count=1&language=en&format=json";
            using var doc = JsonDocument.Parse(await http.GetStringAsync(url, token));
            var results = doc.RootElement.GetProperty("results");
            if (results.GetArrayLength() == 0) throw new InvalidOperationException("Unknown location");
            var city = results[0];
            return (city.GetProperty("latitude").GetDouble(), city.GetProperty("longitude").GetDouble(),
                city.GetProperty("name").GetString() ?? request.Place);
        }

        var json = await http.GetStringAsync("http://ip-api.com/json/?fields=lat,lon,city,country", token);
        using var location = JsonDocument.Parse(json);
        var root = location.RootElement;
        return (root.GetProperty("lat").GetDouble(), root.GetProperty("lon").GetDouble(),
            root.TryGetProperty("city", out var c) ? c.GetString() ?? "" : "");
    }

    public static string FormatTemp(double c) =>
        SettingsStore.Current.UseFahrenheit ? $"{c * 9 / 5 + 32:F0}°F" : $"{c:F0}°C";
}

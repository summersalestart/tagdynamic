using System.Globalization;
using System.Net;
using Xunit;

namespace DynIsland.Tests;

public class WeatherTests
{
    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(request.RequestUri!);
            return respond(token);
        }
    }

    private static Task<HttpResponseMessage> Json(string body) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

    [Fact]
    public void OffCancelsInFlightRequestAndStopsBackgroundWork()
    {
        CancellationToken inFlight = default;
        var handler = new Handler(async token =>
        {
            inFlight = token;
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        using var client = new HttpClient(handler);
        using var weather = new WeatherService(client);
        var settings = new AppSettings { ShowWeather = false };
        weather.ApplySettings(settings);
        Assert.Empty(handler.Requests);
        settings.ShowWeather = true;
        weather.ApplySettings(settings);
        weather.ApplySettings(settings);
        Assert.Single(handler.Requests);
        settings.ShowWeather = false;
        weather.ApplySettings(settings);
        Assert.True(inFlight.IsCancellationRequested);
        Assert.Null(weather.Last);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task CoordinatesAreInvariantAndUnitChangesReuseTheReading()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        var handler = new Handler(_ => Json("""{"current":{"temperature_2m":18.5,"weather_code":61}}"""));
        using var client = new HttpClient(handler);
        using var weather = new WeatherService(client);
        var ready = new TaskCompletionSource<WeatherInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        weather.Updated += w => ready.TrySetResult(w);
        var settings = new AppSettings { AutoLocation = false, ManualLat = 51.5, ManualLon = -0.125 };
        weather.ApplySettings(settings);
        var reading = await ready.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(18.5, reading.TempC);
        Assert.Equal("Light Rain", reading.Condition);
        settings.UseFahrenheit = true;
        weather.ApplySettings(settings);
        Assert.Contains("latitude=51.500&longitude=-0.125", Assert.Single(handler.Requests).Query);
        settings.IslandEnabled = false;
        weather.ApplySettings(settings);
        Assert.Null(weather.Last);
        settings.IslandEnabled = true;
        weather.ApplySettings(settings);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public void FailedManualSearchDoesNotUseIpOrInventALocation()
    {
        var handler = new Handler(_ => Json("""{"results":[]}"""));
        using var client = new HttpClient(handler);
        using var weather = new WeatherService(client);
        weather.ApplySettings(new AppSettings { AutoLocation = false, ManualLocation = "Unknown" });
        Assert.Equal("geocoding-api.open-meteo.com", Assert.Single(handler.Requests).Host);
        Assert.Null(weather.Last);
    }
}

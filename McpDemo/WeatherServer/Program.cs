using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();

[McpServerToolType]
public static class WeatherTools
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    [McpServerTool(Name = "get_weather"), Description("Gets the current real-time weather for a city.")]
    public static async Task<string> GetWeather([Description("City name, e.g. Delhi")] string city)
    {
        try
        {
            // 1. City name -> latitude/longitude
            var geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(city)}&count=1";
            using var geo = JsonDocument.Parse(await Http.GetStringAsync(geoUrl));

            if (!geo.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                return $"Could not find a city named '{city}'.";

            var place = results[0];
            var lat = place.GetProperty("latitude").GetDouble();
            var lon = place.GetProperty("longitude").GetDouble();
            var name = place.GetProperty("name").GetString();
            var country = place.TryGetProperty("country", out var c) ? c.GetString() : "";

            // 2. Coordinates -> current weather
            var wxUrl = FormattableString.Invariant(
                $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,relative_humidity_2m,wind_speed_10m,weather_code");
            using var wx = JsonDocument.Parse(await Http.GetStringAsync(wxUrl));

            var cur = wx.RootElement.GetProperty("current");
            var temp = cur.GetProperty("temperature_2m").GetDouble();
            var humidity = cur.GetProperty("relative_humidity_2m").GetDouble();
            var wind = cur.GetProperty("wind_speed_10m").GetDouble();
            var code = cur.GetProperty("weather_code").GetInt32();

            return $"Weather in {name}, {country}: {temp}°C, {Describe(code)}, " +
                   $"humidity {humidity}%, wind {wind} km/h.";
        }
        catch (Exception ex)
        {
            return $"Weather lookup failed: {ex.Message}";
        }
    }

    private static string Describe(int code) => code switch
    {
        0 => "clear sky",
        1 or 2 or 3 => "partly cloudy",
        45 or 48 => "foggy",
        >= 51 and <= 57 => "drizzle",
        >= 61 and <= 67 => "rain",
        >= 71 and <= 77 => "snow",
        >= 80 and <= 82 => "rain showers",
        >= 95 => "thunderstorm",
        _ => "unknown conditions"
    };
}
//using Microsoft.Extensions.DependencyInjection;
//using Microsoft.Extensions.Hosting;
//using Microsoft.Extensions.Logging;
//using ModelContextProtocol.Server;
//using System.ComponentModel;

//var builder = Host.CreateApplicationBuilder(args);

//// stdout is reserved for the MCP protocol, so send logs to stderr
//builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

//builder.Services
//    .AddMcpServer()
//    .WithStdioServerTransport()
//    .WithToolsFromAssembly();

//await builder.Build().RunAsync();

//[McpServerToolType]
//public static class WeatherTools
//{
//    [McpServerTool(Name = "get_weather"), Description("Gets the current weather for a city.")]
//    public static string GetWeather([Description("City name")] string city)
//    {
//        // Demo data. Replace with a real weather API call if you like.
//        var temp = Random.Shared.Next(15, 38);
//        return $"Weather in {city}: {temp}°C, partly cloudy.";
//    }
//}
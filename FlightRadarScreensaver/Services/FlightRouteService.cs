using FlightRadarScreensaver.Models;
using Newtonsoft.Json.Linq;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;

namespace FlightRadarScreensaver.Services;

/// <summary>
/// Маршрут рейса «откуда–куда» по позывному через открытый api.adsbdb.com.
/// Ответы кэшируются: маршрут рейса не меняется, а кликать можно многократно.
/// </summary>
public class FlightRouteService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

    private readonly HttpClient _httpClient;
    private readonly ConcurrentDictionary<string, (DateTime At, FlightRoute Route)> _cache = new();
    private readonly SemaphoreSlim _gate = new(4);   // не больше 4 одновременных запросов

    public FlightRouteService()
    {
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "FlightRadarScreensaver/1.0");
    }

    public async Task<FlightRoute> GetRouteAsync(string callsign, string icao24, CancellationToken ct = default)
    {
        var normalized = Normalize(callsign);

        if (string.IsNullOrEmpty(normalized)
            || string.Equals(normalized, icao24, StringComparison.OrdinalIgnoreCase))
        {
            return new FlightRoute { Found = false, Error = "Позывной рейса не указан" };
        }

        if (_cache.TryGetValue(normalized, out var cached)
            && DateTime.UtcNow - cached.At < CacheTtl)
        {
            return cached.Route;
        }

        await _gate.WaitAsync(ct);
        FlightRoute route;
        try
        {
            route = await FetchAsync(normalized, ct);
        }
        finally
        {
            _gate.Release();
        }

        _cache[normalized] = (DateTime.UtcNow, route);
        return route;
    }

    private async Task<FlightRoute> FetchAsync(string callsign, CancellationToken ct)
    {
        var url = $"https://api.adsbdb.com/v0/callsign/{Uri.EscapeDataString(callsign)}";

        try
        {
            using var response = await _httpClient.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                App.Log($"adsbdb route {callsign}: HTTP {(int)response.StatusCode}");
                return new FlightRoute { Found = false, Error = "Маршрут не найден" };
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            var root = JObject.Parse(json);
            var flightroute = root["response"]?["flightroute"];
            if (flightroute == null)
                return new FlightRoute { Found = false, Error = "Маршрут не найден" };

            var origin = ParseAirport(flightroute["origin"]);
            var destination = ParseAirport(flightroute["destination"]);
            if (origin == null || destination == null)
                return new FlightRoute { Found = false, Error = "Маршрут не найден" };

            var route = new FlightRoute
            {
                Found = true,
                Airline = flightroute["airline"]?["name"]?.ToString() ?? "",
                CallsignIata = flightroute["callsign_iata"]?.ToString() ?? "",
                Origin = origin,
                Destination = destination
            };

            App.Log($"adsbdb route {callsign}: {origin.Iata}({origin.Icao}) -> {destination.Iata}({destination.Icao})");
            return route;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            App.Log($"adsbdb route FAILED ({callsign}): {ex.Message}");
            return new FlightRoute { Found = false, Error = "Не удалось получить маршрут" };
        }
    }

    private static AirportInfo? ParseAirport(JToken? token)
    {
        if (token is not JObject obj) return null;

        return new AirportInfo
        {
            Iata = obj["iata_code"]?.ToString() ?? "",
            Icao = obj["icao_code"]?.ToString() ?? "",
            Name = obj["name"]?.ToString() ?? "",
            City = obj["municipality"]?.ToString() ?? "",
            Country = obj["country_name"]?.ToString() ?? "",
            Latitude = TryGetDouble(obj["latitude"]),
            Longitude = TryGetDouble(obj["longitude"])
        };
    }

    private static double? TryGetDouble(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null) return null;

        if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
            return token.Value<double>();

        return double.TryParse(token.ToString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static string Normalize(string? callsign)
        => string.IsNullOrWhiteSpace(callsign)
            ? ""
            : callsign.Trim().Replace(" ", string.Empty).ToUpperInvariant();
}

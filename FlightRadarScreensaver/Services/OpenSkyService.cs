using FlightRadarScreensaver.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;
using System.Net.Http;

namespace FlightRadarScreensaver.Services;

public class OpenSkyService
{
    /// <summary>Потолок бортов за один опрос — защита от просадки FPS.</summary>
    private const int MaxFlights = 1200;

    private readonly HttpClient _httpClient;
    private readonly SettingsService _settingsService;

    public OpenSkyService(SettingsService settingsService)
    {
        _settingsService = settingsService;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "FlightRadarScreensaver/1.0");
    }

    public async Task<List<FlightData>> GetFlightsAsync(double lat, double lon, int zoom, CancellationToken ct = default)
    {
        var (minLat, maxLat, minLon, maxLon) = CalculateBoundingBox(lat, lon, zoom);

        var url = $"https://opensky-network.org/api/states/all?lamin={minLat:F4}&lomin={minLon:F4}&lamax={maxLat:F4}&lomax={maxLon:F4}";

        try
        {
            var response = await _httpClient.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                // Область не поддерживается или превышен лимит — берём общую картину
                response = await _httpClient.GetAsync("https://opensky-network.org/api/states/all", ct);
            }

            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(ct);
            var data = JsonConvert.DeserializeObject<OpenSkyResponse>(json);
            var flights = data?.ParseStates() ?? new List<FlightData>();

            App.Log($"OpenSky request bbox=[{minLat:F2}..{maxLat:F2}, {minLon:F2}..{maxLon:F2}] -> {flights.Count} aircraft");

            return Limit(flights, lat, lon, MaxFlights);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"OpenSky API error: {ex.Message}");
            App.Log("OpenSky request FAILED: " + ex.Message);
            return new List<FlightData>();
        }
    }

    /// <summary>
    /// Фактическая траектория текущего рейса борта: массив точек пути
    /// (время, широта, долгота, высота, курс, на земле). Запрашивается
    /// только для выбранного по клику самолёта — не для всех сразу.
    /// </summary>
    public async Task<List<TrackPoint>> GetTrackAsync(string icao24, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(icao24)) return new List<TrackPoint>();

        var url = $"https://opensky-network.org/api/tracks/all?icao24={Uri.EscapeDataString(icao24)}&time=0";

        try
        {
            var json = await _httpClient.GetStringAsync(url, ct);
            var root = JObject.Parse(json);
            var path = root["path"] as JArray;
            var points = new List<TrackPoint>();

            if (path != null)
            {
                foreach (var item in path)
                {
                    if (item is not JArray p || p.Count < 3) continue;

                    var lat = TryGetDouble(p[1]);
                    var lon = TryGetDouble(p[2]);
                    if (lat == null || lon == null) continue;

                    points.Add(new TrackPoint
                    {
                        Time = p[0].Type == JTokenType.Integer ? p[0].Value<long>() : 0,
                        Latitude = lat.Value,
                        Longitude = lon.Value,
                        Altitude = p.Count > 3 ? TryGetDouble(p[3]) : null,
                        TrueTrack = p.Count > 4 ? TryGetDouble(p[4]) : null,
                        OnGround = p.Count > 5 && p[5].Type == JTokenType.Boolean && p[5].Value<bool>()
                    });
                }
            }

            App.Log($"OpenSky track {icao24}: {points.Count} points");
            return SimplifyTrack(points, 1200);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            App.Log($"OpenSky track FAILED ({icao24}): {ex.Message}");
            return new List<TrackPoint>();
        }
    }

    private static List<TrackPoint> SimplifyTrack(List<TrackPoint> points, int maxPoints)
    {
        if (points.Count <= maxPoints) return points;

        var result = new List<TrackPoint>(maxPoints);
        var stride = (points.Count - 1) / (double)(maxPoints - 1);
        for (int i = 0; i < maxPoints; i++)
        {
            var index = (int)Math.Round(i * stride);
            if (index < 0) index = 0;
            if (index >= points.Count) index = points.Count - 1;
            result.Add(points[index]);
        }
        return result;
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

    /// <summary>
    /// При сильном отдалении зума OpenSky возвращает тысячи бортов.
    /// Оставляем те, что ближе к центру карты: именно они попадут в кадр.
    /// Сортировать нужно по расстоянию до центра, а не по модулю координат —
    /// иначе в выборку попадают самолёты над Атлантикой вместо нужного региона.
    /// </summary>
    private static List<FlightData> Limit(List<FlightData> flights, double lat, double lon, int max)
    {
        if (flights.Count <= max) return flights;

        double lonScale = Math.Max(0.15, Math.Cos(lat * Math.PI / 180.0));

        return flights
            .OrderBy(f =>
            {
                double dLat = f.Latitude!.Value - lat;
                double dLon = (f.Longitude!.Value - lon) * lonScale;
                return dLat * dLat + dLon * dLon;
            })
            .Take(max)
            .ToList();
    }

    private static (double minLat, double maxLat, double minLon, double maxLon) CalculateBoundingBox(double lat, double lon, int zoom)
    {
        // Видимая область на 1920x1080: 360° делятся на 2^zoom по широте.
        var latSpan = 170.0 / Math.Pow(2, zoom) * 2.2;
        var lonSpan = latSpan / Math.Max(0.15, Math.Cos(lat * Math.PI / 180.0));

        return (
            Math.Max(-90, lat - latSpan),
            Math.Min(90, lat + latSpan),
            Math.Max(-180, lon - lonSpan),
            Math.Min(180, lon + lonSpan)
        );
    }
}
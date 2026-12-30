namespace FlightRadarScreensaver.Models;

public class AirportInfo
{
    public string Iata { get; set; } = "";
    public string Icao { get; set; } = "";
    public string Name { get; set; } = "";
    public string City { get; set; } = "";
    public string Country { get; set; } = "";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}

public class FlightRoute
{
    public bool Found { get; set; }
    public string Airline { get; set; } = "";
    public string CallsignIata { get; set; } = "";
    public AirportInfo? Origin { get; set; }
    public AirportInfo? Destination { get; set; }
    public string? Error { get; set; }
}

public class TrackPoint
{
    public long Time { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public double? Altitude { get; set; }
    public double? TrueTrack { get; set; }
    public bool OnGround { get; set; }
}

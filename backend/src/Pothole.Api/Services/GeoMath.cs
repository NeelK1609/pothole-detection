using NetTopologySuite.Geometries;

namespace Pothole.Api.Services;

public static class GeoMath
{
    public const int Wgs84Srid = 4326;
    private const double EarthRadiusMeters = 6_371_008.8;
    private const double MetersPerDegreeLat = 111_320;

    /// <summary>Size of a locking grid cell in degrees (~1.1 km of latitude).</summary>
    public const double LockCellDegrees = 0.01;

    public static Point ToPoint(double latitude, double longitude) =>
        new(longitude, latitude) { SRID = Wgs84Srid };

    public static bool IsValidCoordinate(double latitude, double longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180 &&
        !(latitude == 0 && longitude == 0); // "null island" almost always means no GPS fix

    public static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * EarthRadiusMeters * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>
    /// Returns the advisory-lock keys of every grid cell that a circle of <paramref name="radiusMeters"/>
    /// around the point touches, sorted so concurrent callers always lock in the same order
    /// (which prevents deadlocks). Two detections close enough to merge always share at least one key.
    /// </summary>
    public static IReadOnlyList<long> LockKeysFor(double latitude, double longitude, double radiusMeters)
    {
        var dLat = radiusMeters / MetersPerDegreeLat;
        var cos = Math.Max(Math.Cos(latitude * Math.PI / 180), 0.01);
        var dLon = radiusMeters / (MetersPerDegreeLat * cos);

        long Cell(double v) => (long)Math.Floor(v / LockCellDegrees);

        var keys = new SortedSet<long>();
        for (var latCell = Cell(latitude - dLat); latCell <= Cell(latitude + dLat); latCell++)
        for (var lonCell = Cell(longitude - dLon); lonCell <= Cell(longitude + dLon); lonCell++)
            keys.Add(latCell * 1_000_000L + lonCell);
        return keys.ToList();
    }
}

using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.Geometry;

public sealed class HaversineDistanceCalc
{
    public const double DefaultEarthRadiusKm = 6371.0088;
    public const double EarthRadiusMeters = 6371008.8;
    public const double EarthRadiusMiles = 3958.761316;
    private const double DegreesToRadians = Math.PI / 180.0;
    private const double RadiansToDegrees = 180.0 / Math.PI;

    public double EarthRadiusKm { get; }

    public HaversineDistanceCalc(double earthRadiusKm = DefaultEarthRadiusKm)
    {
        if (!double.IsFinite(earthRadiusKm) || earthRadiusKm <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(earthRadiusKm), earthRadiusKm, "Earth radius must be positive and finite.");
        }

        EarthRadiusKm = earthRadiusKm;
    }

    public double DistanceKm(double lat1, double lon1, double lat2, double lon2)
    {
        ValidateLatitude(lat1, nameof(lat1));
        ValidateLongitude(lon1, nameof(lon1));
        ValidateLatitude(lat2, nameof(lat2));
        ValidateLongitude(lon2, nameof(lon2));

        double dLat = (lat2 - lat1) * DegreesToRadians;
        double dLon = (lon2 - lon1) * DegreesToRadians;
        double rLat1 = lat1 * DegreesToRadians;
        double rLat2 = lat2 * DegreesToRadians;

        double sinHalfLat = Math.Sin(dLat * 0.5);
        double sinHalfLon = Math.Sin(dLon * 0.5);
        double a = (sinHalfLat * sinHalfLat) + (Math.Cos(rLat1) * Math.Cos(rLat2) * sinHalfLon * sinHalfLon);
        double clampedA = Math.Clamp(a, 0.0, 1.0);
        double centralAngle = 2.0 * Math.Atan2(Math.Sqrt(clampedA), Math.Sqrt(1.0 - clampedA));
        return EarthRadiusKm * centralAngle;
    }

    public double DistanceMeters(double lat1, double lon1, double lat2, double lon2)
    {
        return DistanceKm(lat1, lon1, lat2, lon2) * 1000.0;
    }

    public double DistanceMiles(double lat1, double lon1, double lat2, double lon2)
    {
        return DistanceKm(lat1, lon1, lat2, lon2) * (EarthRadiusMiles / DefaultEarthRadiusKm);
    }

    public double DistanceKm(PointCoordinate2D firstLonLat, PointCoordinate2D secondLonLat)
    {
        ArgumentNullException.ThrowIfNull(firstLonLat);
        ArgumentNullException.ThrowIfNull(secondLonLat);
        return DistanceKm(firstLonLat.Y, firstLonLat.X, secondLonLat.Y, secondLonLat.X);
    }

    public double InitialBearingDegrees(double lat1, double lon1, double lat2, double lon2)
    {
        ValidateLatitude(lat1, nameof(lat1));
        ValidateLongitude(lon1, nameof(lon1));
        ValidateLatitude(lat2, nameof(lat2));
        ValidateLongitude(lon2, nameof(lon2));

        double rLat1 = lat1 * DegreesToRadians;
        double rLat2 = lat2 * DegreesToRadians;
        double dLon = (lon2 - lon1) * DegreesToRadians;

        double y = Math.Sin(dLon) * Math.Cos(rLat2);
        double x = (Math.Cos(rLat1) * Math.Sin(rLat2)) - (Math.Sin(rLat1) * Math.Cos(rLat2) * Math.Cos(dLon));
        return NormalizeBearing(Math.Atan2(y, x) * RadiansToDegrees);
    }

    public double FinalBearingDegrees(double lat1, double lon1, double lat2, double lon2)
    {
        double reverseBearing = InitialBearingDegrees(lat2, lon2, lat1, lon1);
        return NormalizeBearing(reverseBearing + 180.0);
    }

    public PointCoordinate2D DestinationPoint(double lat, double lon, double bearingDegrees, double distanceKm)
    {
        ValidateLatitude(lat, nameof(lat));
        ValidateLongitude(lon, nameof(lon));
        if (!double.IsFinite(bearingDegrees))
        {
            throw new ArgumentOutOfRangeException(nameof(bearingDegrees), bearingDegrees, "Bearing must be finite.");
        }

        if (!double.IsFinite(distanceKm) || distanceKm < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(distanceKm), distanceKm, "Distance must be non-negative and finite.");
        }

        double angularDistance = distanceKm / EarthRadiusKm;
        double bearingRad = bearingDegrees * DegreesToRadians;
        double rLat1 = lat * DegreesToRadians;
        double rLon1 = lon * DegreesToRadians;

        double sinLat2 = (Math.Sin(rLat1) * Math.Cos(angularDistance))
            + (Math.Cos(rLat1) * Math.Sin(angularDistance) * Math.Cos(bearingRad));
        double rLat2 = Math.Asin(Math.Clamp(sinLat2, -1.0, 1.0));

        double y = Math.Sin(bearingRad) * Math.Sin(angularDistance) * Math.Cos(rLat1);
        double x = Math.Cos(angularDistance) - (Math.Sin(rLat1) * Math.Sin(rLat2));
        double rLon2 = rLon1 + Math.Atan2(y, x);

        return new PointCoordinate2D(NormalizeLongitude(rLon2 * RadiansToDegrees), rLat2 * RadiansToDegrees);
    }

    public PointCoordinate2D Midpoint(double lat1, double lon1, double lat2, double lon2)
    {
        ValidateLatitude(lat1, nameof(lat1));
        ValidateLongitude(lon1, nameof(lon1));
        ValidateLatitude(lat2, nameof(lat2));
        ValidateLongitude(lon2, nameof(lon2));

        double rLat1 = lat1 * DegreesToRadians;
        double rLat2 = lat2 * DegreesToRadians;
        double dLon = (lon2 - lon1) * DegreesToRadians;

        double bx = Math.Cos(rLat2) * Math.Cos(dLon);
        double by = Math.Cos(rLat2) * Math.Sin(dLon);
        double rLatMid = Math.Atan2(
            Math.Sin(rLat1) + Math.Sin(rLat2),
            Math.Sqrt(((Math.Cos(rLat1) + bx) * (Math.Cos(rLat1) + bx)) + (by * by)));
        double rLonMid = (lon1 * DegreesToRadians) + Math.Atan2(by, Math.Cos(rLat1) + bx);

        return new PointCoordinate2D(NormalizeLongitude(rLonMid * RadiansToDegrees), rLatMid * RadiansToDegrees);
    }

    public double PathLengthKm(IReadOnlyList<PointCoordinate2D> lonLatPath)
    {
        ArgumentNullException.ThrowIfNull(lonLatPath);
        if (lonLatPath.Count < 2)
        {
            return 0.0;
        }

        double total = 0.0;
        for (int i = 0; i < lonLatPath.Count - 1; i++)
        {
            total += DistanceKm(lonLatPath[i], lonLatPath[i + 1]);
        }

        return total;
    }

    public bool IsWithinRadiusKm(double lat1, double lon1, double lat2, double lon2, double radiusKm)
    {
        if (!double.IsFinite(radiusKm) || radiusKm < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(radiusKm), radiusKm, "Radius must be non-negative and finite.");
        }

        return DistanceKm(lat1, lon1, lat2, lon2) <= radiusKm;
    }

    public BoundingBox2D BoundingBoxForRadiusKm(double lat, double lon, double radiusKm)
    {
        ValidateLatitude(lat, nameof(lat));
        ValidateLongitude(lon, nameof(lon));
        if (!double.IsFinite(radiusKm) || radiusKm < 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(radiusKm), radiusKm, "Radius must be non-negative and finite.");
        }

        double angularDist = radiusKm / EarthRadiusKm;
        double latDelta = angularDist * RadiansToDegrees;
        double minLat = Math.Max(-90.0, lat - latDelta);
        double maxLat = Math.Min(90.0, lat + latDelta);

        if (minLat <= -90.0 || maxLat >= 90.0)
        {
            return new BoundingBox2D(-180.0, minLat, 180.0, maxLat);
        }

        double rLat = lat * DegreesToRadians;
        double sinDeltaLon = Math.Sin(angularDist) / Math.Cos(rLat);
        if (Math.Abs(sinDeltaLon) >= 1.0)
        {
            return new BoundingBox2D(-180.0, minLat, 180.0, maxLat);
        }

        double lonDelta = Math.Asin(sinDeltaLon) * RadiansToDegrees;
        double minLon = Math.Max(-180.0, lon - lonDelta);
        double maxLon = Math.Min(180.0, lon + lonDelta);
        return new BoundingBox2D(minLon, minLat, maxLon, maxLat);
    }

    public static double NormalizeLongitude(double longitude)
    {
        double normalized = ((longitude + 540.0) % 360.0) - 180.0;
        return normalized < -180.0 ? normalized + 360.0 : normalized;
    }

    public static double NormalizeBearing(double bearingDegrees)
    {
        double normalized = bearingDegrees % 360.0;
        return normalized < 0.0 ? normalized + 360.0 : normalized;
    }

    private static void ValidateLatitude(double latitude, string paramName)
    {
        if (!double.IsFinite(latitude) || latitude < -90.0 || latitude > 90.0)
        {
            throw new ArgumentOutOfRangeException(paramName, latitude, "Latitude must be between -90 and 90 degrees.");
        }
    }

    private static void ValidateLongitude(double longitude, string paramName)
    {
        if (!double.IsFinite(longitude) || longitude < -180.0 || longitude > 180.0)
        {
            throw new ArgumentOutOfRangeException(paramName, longitude, "Longitude must be between -180 and 180 degrees.");
        }
    }
}

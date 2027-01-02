using System;
using System.Collections.Generic;

namespace Strata.Core.Spatial.Grid;

public enum GeohashDirection
{
    North = 0,
    NorthEast = 1,
    East = 2,
    SouthEast = 3,
    South = 4,
    SouthWest = 5,
    West = 6,
    NorthWest = 7
}

public readonly record struct GeohashBounds(
    double MinLatitude,
    double MaxLatitude,
    double MinLongitude,
    double MaxLongitude)
{
    public double CenterLatitude => (MinLatitude + MaxLatitude) * 0.5;
    public double CenterLongitude => (MinLongitude + MaxLongitude) * 0.5;
    public double LatitudeError => (MaxLatitude - MinLatitude) * 0.5;
    public double LongitudeError => (MaxLongitude - MinLongitude) * 0.5;
    public double HeightDegrees => MaxLatitude - MinLatitude;
    public double WidthDegrees => MaxLongitude - MinLongitude;

    public bool Contains(double latitude, double longitude) =>
        latitude >= MinLatitude && latitude <= MaxLatitude &&
        longitude >= MinLongitude && longitude <= MaxLongitude;
}

public sealed class GeohashEncoderDecoder
{
    private const string Base32Alphabet = "0123456789bcdefghjkmnpqrstuvwxyz";
    public const int MinPrecision = 1;
    public const int MaxPrecision = 12;

    private static readonly int[] DecodeMap = BuildDecodeMap();
    private static readonly int[] BitMasks = { 16, 8, 4, 2, 1 };

    private static readonly string[,] NeighborTables =
    {
        { "p0r21436x8zb9dcf5h7kjnmqesgutwvy", "bc01fg45238967deuvhjyznpkmstqrwx" },
        { "14365h7k9dcfesgujnmqp0r2twvyx8zb", "238967debc01fg45kmstqrwxuvhjyznp" },
        { "bc01fg45238967deuvhjyznpkmstqrwx", "p0r21436x8zb9dcf5h7kjnmqesgutwvy" },
        { "238967debc01fg45kmstqrwxuvhjyznp", "14365h7k9dcfesgujnmqp0r2twvyx8zb" }
    };

    private static readonly string[,] BorderTables =
    {
        { "prxz", "bcfguvyz" },
        { "028b", "0145hjnp" },
        { "bcfguvyz", "prxz" },
        { "0145hjnp", "028b" }
    };

    public string Encode(double latitude, double longitude, int precision = 9)
    {
        if (double.IsNaN(latitude) || latitude < -90.0 || latitude > 90.0)
        {
            throw new ArgumentOutOfRangeException(nameof(latitude), latitude, "Latitude must be between -90 and 90.");
        }

        if (double.IsNaN(longitude) || longitude < -180.0 || longitude > 180.0)
        {
            throw new ArgumentOutOfRangeException(nameof(longitude), longitude, "Longitude must be between -180 and 180.");
        }

        if (precision < MinPrecision || precision > MaxPrecision)
        {
            throw new ArgumentOutOfRangeException(nameof(precision), precision, "Precision must be between 1 and 12.");
        }

        double minLat = -90.0;
        double maxLat = 90.0;
        double minLon = -180.0;
        double maxLon = 180.0;
        bool isEvenBit = true;
        int bitIndex = 0;
        int currentChar = 0;
        char[] output = new char[precision];
        int outputIndex = 0;

        while (outputIndex < precision)
        {
            if (isEvenBit)
            {
                double mid = (minLon + maxLon) * 0.5;
                if (longitude >= mid)
                {
                    currentChar |= BitMasks[bitIndex];
                    minLon = mid;
                }
                else
                {
                    maxLon = mid;
                }
            }
            else
            {
                double mid = (minLat + maxLat) * 0.5;
                if (latitude >= mid)
                {
                    currentChar |= BitMasks[bitIndex];
                    minLat = mid;
                }
                else
                {
                    maxLat = mid;
                }
            }

            isEvenBit = !isEvenBit;
            bitIndex++;

            if (bitIndex == 5)
            {
                output[outputIndex++] = Base32Alphabet[currentChar];
                bitIndex = 0;
                currentChar = 0;
            }
        }

        return new string(output);
    }

    public GeohashBounds DecodeBoundingBox(string geohash)
    {
        if (string.IsNullOrEmpty(geohash))
        {
            throw new ArgumentException("Geohash must not be null or empty.", nameof(geohash));
        }

        double minLat = -90.0;
        double maxLat = 90.0;
        double minLon = -180.0;
        double maxLon = 180.0;
        bool isEvenBit = true;

        for (int i = 0; i < geohash.Length; i++)
        {
            int charValue = DecodeChar(geohash[i]);
            for (int bit = 0; bit < 5; bit++)
            {
                bool isSet = (charValue & BitMasks[bit]) != 0;
                if (isEvenBit)
                {
                    double mid = (minLon + maxLon) * 0.5;
                    if (isSet)
                    {
                        minLon = mid;
                    }
                    else
                    {
                        maxLon = mid;
                    }
                }
                else
                {
                    double mid = (minLat + maxLat) * 0.5;
                    if (isSet)
                    {
                        minLat = mid;
                    }
                    else
                    {
                        maxLat = mid;
                    }
                }

                isEvenBit = !isEvenBit;
            }
        }

        return new GeohashBounds(minLat, maxLat, minLon, maxLon);
    }

    public (double Latitude, double Longitude) DecodeCenter(string geohash)
    {
        GeohashBounds bounds = DecodeBoundingBox(geohash);
        return (bounds.CenterLatitude, bounds.CenterLongitude);
    }

    public string GetNeighbor(string geohash, GeohashDirection direction)
    {
        if (string.IsNullOrEmpty(geohash))
        {
            throw new ArgumentException("Geohash must not be null or empty.", nameof(geohash));
        }

        string normalized = geohash.ToLowerInvariant();
        return direction switch
        {
            GeohashDirection.North => GetAdjacentCardinal(normalized, 0),
            GeohashDirection.South => GetAdjacentCardinal(normalized, 1),
            GeohashDirection.East => GetAdjacentCardinal(normalized, 2),
            GeohashDirection.West => GetAdjacentCardinal(normalized, 3),
            GeohashDirection.NorthEast => GetAdjacentCardinal(GetAdjacentCardinal(normalized, 0), 2),
            GeohashDirection.NorthWest => GetAdjacentCardinal(GetAdjacentCardinal(normalized, 0), 3),
            GeohashDirection.SouthEast => GetAdjacentCardinal(GetAdjacentCardinal(normalized, 1), 2),
            GeohashDirection.SouthWest => GetAdjacentCardinal(GetAdjacentCardinal(normalized, 1), 3),
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Unsupported direction.")
        };
    }

    public Dictionary<GeohashDirection, string> GetNeighbors(string geohash)
    {
        string normalized = string.IsNullOrEmpty(geohash)
            ? throw new ArgumentException("Geohash must not be null or empty.", nameof(geohash))
            : geohash.ToLowerInvariant();

        string north = GetAdjacentCardinal(normalized, 0);
        string south = GetAdjacentCardinal(normalized, 1);
        string east = GetAdjacentCardinal(normalized, 2);
        string west = GetAdjacentCardinal(normalized, 3);

        return new Dictionary<GeohashDirection, string>(8)
        {
            [GeohashDirection.North] = north,
            [GeohashDirection.NorthEast] = GetAdjacentCardinal(north, 2),
            [GeohashDirection.East] = east,
            [GeohashDirection.SouthEast] = GetAdjacentCardinal(south, 2),
            [GeohashDirection.South] = south,
            [GeohashDirection.SouthWest] = GetAdjacentCardinal(south, 3),
            [GeohashDirection.West] = west,
            [GeohashDirection.NorthWest] = GetAdjacentCardinal(north, 3)
        };
    }

    public string GetCommonPrefix(string first, string second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        int limit = Math.Min(first.Length, second.Length);
        int length = 0;
        while (length < limit && char.ToLowerInvariant(first[length]) == char.ToLowerInvariant(second[length]))
        {
            length++;
        }

        return length == 0 ? string.Empty : first.Substring(0, length).ToLowerInvariant();
    }

    public List<string> ComputeCellsForBoundingBox(
        double minLatitude,
        double minLongitude,
        double maxLatitude,
        double maxLongitude,
        int precision,
        int maxCells = 4096)
    {
        if (minLatitude > maxLatitude || minLatitude < -90.0 || maxLatitude > 90.0)
        {
            throw new ArgumentOutOfRangeException(nameof(minLatitude), "Invalid latitude bounds.");
        }

        if (minLongitude < -180.0 || maxLongitude > 180.0 || minLongitude > maxLongitude)
        {
            throw new ArgumentOutOfRangeException(nameof(minLongitude), "Invalid longitude bounds.");
        }

        if (precision < MinPrecision || precision > MaxPrecision)
        {
            throw new ArgumentOutOfRangeException(nameof(precision), precision, "Precision must be between 1 and 12.");
        }

        if (maxCells <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCells), maxCells, "Max cells must be positive.");
        }

        string startHash = Encode(minLatitude, minLongitude, precision);
        GeohashBounds cellBounds = DecodeBoundingBox(startHash);
        double latStep = cellBounds.HeightDegrees;
        double lonStep = cellBounds.WidthDegrees;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();

        double currentLat = Math.Max(-90.0, cellBounds.CenterLatitude);
        while (currentLat - latStep * 0.5 <= maxLatitude && result.Count < maxCells)
        {
            double clampedLat = Math.Min(90.0, currentLat);
            double currentLon = Math.Max(-180.0, cellBounds.CenterLongitude);
            while (currentLon - lonStep * 0.5 <= maxLongitude && result.Count < maxCells)
            {
                double clampedLon = Math.Min(180.0, currentLon);
                string hash = Encode(clampedLat, clampedLon, precision);
                if (seen.Add(hash))
                {
                    result.Add(hash);
                }

                currentLon += lonStep;
            }

            currentLat += latStep;
        }

        return result;
    }

    private static string GetAdjacentCardinal(string geohash, int directionIndex)
    {
        char lastChar = geohash[^1];
        DecodeChar(lastChar);
        int parity = geohash.Length & 1;
        string parent = geohash.Length > 1 ? geohash.Substring(0, geohash.Length - 1) : string.Empty;

        if (BorderTables[directionIndex, parity].IndexOf(lastChar) >= 0 && parent.Length > 0)
        {
            parent = GetAdjacentCardinal(parent, directionIndex);
        }

        int indexInNeighbor = NeighborTables[directionIndex, parity].IndexOf(lastChar);
        if (indexInNeighbor < 0)
        {
            throw new ArgumentException($"Invalid geohash character '{lastChar}'.", nameof(geohash));
        }

        return parent + Base32Alphabet[indexInNeighbor];
    }

    private static int DecodeChar(char ch)
    {
        int code = char.ToLowerInvariant(ch);
        if (code < 0 || code >= DecodeMap.Length || DecodeMap[code] < 0)
        {
            throw new ArgumentException($"Invalid geohash character '{ch}'.", nameof(ch));
        }

        return DecodeMap[code];
    }

    private static int[] BuildDecodeMap()
    {
        int[] map = new int[128];
        Array.Fill(map, -1);
        for (int i = 0; i < Base32Alphabet.Length; i++)
        {
            map[Base32Alphabet[i]] = i;
        }

        return map;
    }
}

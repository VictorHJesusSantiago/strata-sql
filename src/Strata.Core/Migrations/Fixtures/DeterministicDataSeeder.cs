using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Strata.Core.Migrations.Fixtures;

public sealed class DeterministicDataSeeder
{
    private const string LowerAlphaDigits = "abcdefghijklmnopqrstuvwxyz0123456789";
    private const string EmailDomains = "example.com|strata.test|fixture.local|data.dev";
    private static readonly string[] DomainList = EmailDomains.Split('|');
    private static readonly DateTimeOffset EpochStart = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly ulong _initialSeed;
    private ulong _state;

    public DeterministicDataSeeder(ulong seed)
    {
        _initialSeed = seed;
        _state = MixSeed(seed);
    }

    public DeterministicDataSeeder(int seed)
        : this(unchecked((ulong)(long)seed))
    {
    }

    public ulong Seed => _initialSeed;

    public ulong NextUInt64()
    {
        ulong z = (_state += 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    public int NextInt32(int minInclusive, int maxExclusive)
    {
        if (minInclusive >= maxExclusive)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExclusive), maxExclusive, "maxExclusive must be greater than minInclusive.");
        }

        ulong range = (ulong)((long)maxExclusive - minInclusive);
        ulong scaled = NextBoundedUInt64(range);
        return (int)(minInclusive + (long)scaled);
    }

    public long NextInt64(long minInclusive, long maxExclusive)
    {
        if (minInclusive >= maxExclusive)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExclusive), maxExclusive, "maxExclusive must be greater than minInclusive.");
        }

        ulong range = unchecked((ulong)(maxExclusive - minInclusive));
        ulong scaled = NextBoundedUInt64(range);
        return unchecked(minInclusive + (long)scaled);
    }

    public double NextDouble()
    {
        return (NextUInt64() >> 11) * (1.0 / (1UL << 53));
    }

    public bool NextBoolean(double trueProbability = 0.5)
    {
        if (double.IsNaN(trueProbability) || double.IsInfinity(trueProbability) || trueProbability < 0.0 || trueProbability > 1.0)
        {
            throw new ArgumentOutOfRangeException(nameof(trueProbability), trueProbability, "Probability must be between 0 and 1.");
        }

        if (trueProbability == 0.0)
        {
            return false;
        }

        if (trueProbability == 1.0)
        {
            return true;
        }

        return NextDouble() < trueProbability;
    }

    public string NextString(int minLength, int maxLength, string? alphabet = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(minLength);
        if (maxLength < minLength)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLength), maxLength, "maxLength must be >= minLength.");
        }

        string chars = string.IsNullOrEmpty(alphabet) ? LowerAlphaDigits : alphabet;
        int length = minLength == maxLength ? minLength : NextInt32(minLength, maxLength + 1);
        char[] buffer = new char[length];
        for (int i = 0; i < length; i++)
        {
            buffer[i] = chars[NextInt32(0, chars.Length)];
        }

        return new string(buffer);
    }

    public string NextEmail(string? prefix = null)
    {
        string local = string.IsNullOrWhiteSpace(prefix)
            ? NextString(6, 12)
            : $"{prefix.Trim().ToLowerInvariant()}_{NextInt32(1000, 999999).ToString(CultureInfo.InvariantCulture)}";
        string domain = Pick(DomainList);
        return $"{local}@{domain}";
    }

    public decimal NextDecimal(decimal minInclusive, decimal maxInclusive, int scale = 2)
    {
        if (minInclusive > maxInclusive)
        {
            throw new ArgumentOutOfRangeException(nameof(maxInclusive), maxInclusive, "maxInclusive must be >= minInclusive.");
        }

        if (scale < 0 || scale > 6)
        {
            throw new ArgumentOutOfRangeException(nameof(scale), scale, "Scale must be between 0 and 6.");
        }

        double factor = NextDouble();
        decimal span = maxInclusive - minInclusive;
        decimal raw = minInclusive + (span * (decimal)factor);
        return Math.Round(raw, scale, MidpointRounding.AwayFromZero);
    }

    public DateTimeOffset NextDateTimeOffset(int maxDaysFromEpoch = 1825)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDaysFromEpoch);
        long totalSeconds = (long)maxDaysFromEpoch * 86400L;
        long offset = NextInt64(0L, totalSeconds);
        return EpochStart.AddSeconds(offset);
    }

    public byte[] NextBytes(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        byte[] result = new byte[length];
        int index = 0;
        while (index < length)
        {
            ulong value = NextUInt64();
            int remaining = Math.Min(8, length - index);
            for (int i = 0; i < remaining; i++)
            {
                result[index++] = (byte)(value >> (i * 8));
            }
        }

        return result;
    }

    public T Pick<T>(IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("Collection must not be empty.", nameof(items));
        }

        return items[NextInt32(0, items.Count)];
    }

    public void Shuffle<T>(IList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        for (int i = items.Count - 1; i > 0; i--)
        {
            int j = NextInt32(0, i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    public T? NextNullable<T>(double nullProbability, Func<DeterministicDataSeeder, T> factory) where T : struct
    {
        ArgumentNullException.ThrowIfNull(factory);
        if (NextBoolean(nullProbability))
        {
            return null;
        }

        return factory(this);
    }

    public DeterministicDataSeeder DeriveSeeder(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ulong derived = ComputeFnv1a64(scope, _initialSeed);
        return new DeterministicDataSeeder(derived);
    }

    public void Reset()
    {
        _state = MixSeed(_initialSeed);
    }

    private ulong NextBoundedUInt64(ulong bound)
    {
        ulong threshold = unchecked(0UL - bound) % bound;
        while (true)
        {
            ulong value = NextUInt64();
            if (value >= threshold)
            {
                return value % bound;
            }
        }
    }

    private static ulong MixSeed(ulong seed)
    {
        ulong z = seed + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static ulong ComputeFnv1a64(string text, ulong seed)
    {
        ulong hash = 14695981039346656037UL ^ seed;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        for (int i = 0; i < bytes.Length; i++)
        {
            hash ^= bytes[i];
            hash *= 1099511628211UL;
        }

        return MixSeed(hash);
    }
}

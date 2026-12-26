using System;
using System.Collections.Generic;
using System.Globalization;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Temporal;

/// <summary>
/// Carimbo de data e hora sem fuso horário (TIMESTAMP WITHOUT TIME ZONE),
/// com precisão de microssegundos.
/// </summary>
public readonly record struct SqlTimestamp : IComparable<SqlTimestamp>
{
    public static readonly SqlTimestamp MinValue = new(1, 1, 1, 0, 0, 0, 0);
    public static readonly SqlTimestamp MaxValue = new(9999, 12, 31, 23, 59, 59, 999_999);
    public static readonly SqlTimestamp UnixEpoch = new(1970, 1, 1, 0, 0, 0, 0);

    public int Year { get; }
    public int Month { get; }
    public int Day { get; }
    public int Hour { get; }
    public int Minute { get; }
    public int Second { get; }
    public int Microsecond { get; }

    public SqlTimestamp(int year, int month, int day, int hour, int minute, int second, int microsecond = 0)
    {
        DateCalendarEngine.ValidateDate(year, month, day);
        TimestampUtcConverter.ValidateTimeParts(hour, minute, second, microsecond);
        Year = year;
        Month = month;
        Day = day;
        Hour = hour;
        Minute = minute;
        Second = second;
        Microsecond = microsecond;
    }

    public SqlTimestamp(SqlDate date, int hour, int minute, int second, int microsecond = 0)
        : this(date.Year, date.Month, date.Day, hour, minute, second, microsecond)
    {
    }

    public SqlDate Date => new(Year, Month, Day);

    public long TimeOfDayMicroseconds =>
        (((Hour * 60L) + Minute) * 60L + Second) * TimestampUtcConverter.MicrosecondsPerSecond + Microsecond;

    public int CompareTo(SqlTimestamp other)
    {
        int cmp = Date.CompareTo(other.Date);
        if (cmp != 0)
        {
            return cmp;
        }
        return TimeOfDayMicroseconds.CompareTo(other.TimeOfDayMicroseconds);
    }

    public string ToIsoString(bool includeFractionalIfZero = false)
    {
        if (Microsecond == 0 && !includeFractionalIfZero)
        {
            return $"{Year:D4}-{Month:D2}-{Day:D2}T{Hour:D2}:{Minute:D2}:{Second:D2}";
        }
        return $"{Year:D4}-{Month:D2}-{Day:D2}T{Hour:D2}:{Minute:D2}:{Second:D2}.{Microsecond:D6}";
    }

    public override string ToString() => ToIsoString();

    public static bool operator <(SqlTimestamp left, SqlTimestamp right) => left.CompareTo(right) < 0;
    public static bool operator <=(SqlTimestamp left, SqlTimestamp right) => left.CompareTo(right) <= 0;
    public static bool operator >(SqlTimestamp left, SqlTimestamp right) => left.CompareTo(right) > 0;
    public static bool operator >=(SqlTimestamp left, SqlTimestamp right) => left.CompareTo(right) >= 0;
}

public enum DstAmbiguousPolicy
{
    PreferEarlier = 1,
    PreferLater = 2,
    ThrowError = 3
}

public enum DstGapPolicy
{
    ThrowError = 1,
    ShiftForward = 2,
    ClampToTransition = 3
}

public readonly record struct ZonedConversionResult(
    SqlTimestamp LocalTimestamp,
    long UtcMicroseconds,
    int OffsetMinutes,
    bool IsDaylightSavingTime,
    bool WasAmbiguous,
    bool WasGapAdjusted);

/// <summary>
/// Conversor bidirecional entre timestamps locais, fusos IANA/Windows e instantes UTC
/// normalizados em microssegundos Unix, tratando lacunas e ambiguidades de horário de verão.
/// </summary>
public sealed class TimestampUtcConverter
{
    public const long MicrosecondsPerSecond = 1_000_000L;
    public const long MicrosecondsPerMinute = 60_000_000L;
    public const long MicrosecondsPerHour = 3_600_000_000L;
    public const long MicrosecondsPerDay = 86_400_000_000L;
    public const int MinOffsetMinutes = -840;
    public const int MaxOffsetMinutes = 840;
    public const long MinUtcMicroseconds = DateCalendarEngine.MinUnixDays * MicrosecondsPerDay;
    public const long MaxUtcMicroseconds = (DateCalendarEngine.MaxUnixDays * MicrosecondsPerDay) + (MicrosecondsPerDay - 1L);

    private static readonly Dictionary<string, int> FixedZoneAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UTC"] = 0,
        ["GMT"] = 0,
        ["Z"] = 0,
        ["TAI"] = 0
    };

    public static void ValidateTimeParts(int hour, int minute, int second, int microsecond)
    {
        if (hour < 0 || hour > 23)
        {
            throw new StrataStorageException("ST3110", $"Hora '{hour}' inválida; esperado entre 0 e 23.");
        }
        if (minute < 0 || minute > 59)
        {
            throw new StrataStorageException("ST3110", $"Minuto '{minute}' inválido; esperado entre 0 e 59.");
        }
        if (second < 0 || second > 59)
        {
            throw new StrataStorageException("ST3110", $"Segundo '{second}' inválido; esperado entre 0 e 59.");
        }
        if (microsecond < 0 || microsecond > 999_999)
        {
            throw new StrataStorageException("ST3110", $"Microssegundo '{microsecond}' inválido; esperado entre 0 e 999999.");
        }
    }

    public static void ValidateUtcRange(Int128 utcMicroseconds)
    {
        if (utcMicroseconds < MinUtcMicroseconds || utcMicroseconds > MaxUtcMicroseconds)
        {
            throw new StrataStorageException(
                "ST3111",
                $"Instante UTC '{utcMicroseconds}' fora do intervalo SQL válido.");
        }
    }

    public static void ValidateOffsetMinutes(int offsetMinutes)
    {
        if (offsetMinutes < MinOffsetMinutes || offsetMinutes > MaxOffsetMinutes)
        {
            throw new StrataStorageException(
                "ST3114",
                $"Offset UTC '{offsetMinutes}' minutos fora do intervalo permitido [{MinOffsetMinutes}, {MaxOffsetMinutes}].");
        }
    }

    public static long FloorDiv(long dividend, long divisor)
    {
        long quotient = dividend / divisor;
        long remainder = dividend % divisor;
        if (remainder != 0 && ((remainder < 0) ^ (divisor < 0)))
        {
            quotient--;
        }
        return quotient;
    }

    public static long FloorMod(long dividend, long divisor)
    {
        long remainder = dividend % divisor;
        if (remainder != 0 && ((remainder < 0) ^ (divisor < 0)))
        {
            remainder += divisor;
        }
        return remainder;
    }

    public long ToEpochMicroseconds(SqlTimestamp naiveUtc)
    {
        long days = DateCalendarEngine.ToUnixDays(naiveUtc.Date);
        Int128 total = ((Int128)days * MicrosecondsPerDay) + naiveUtc.TimeOfDayMicroseconds;
        ValidateUtcRange(total);
        return (long)total;
    }

    public SqlTimestamp FromEpochMicroseconds(long utcMicroseconds)
    {
        ValidateUtcRange(utcMicroseconds);
        long days = FloorDiv(utcMicroseconds, MicrosecondsPerDay);
        long timeUs = FloorMod(utcMicroseconds, MicrosecondsPerDay);
        SqlDate date = DateCalendarEngine.CivilFromDays(days);
        int hour = (int)(timeUs / MicrosecondsPerHour);
        long remHour = timeUs % MicrosecondsPerHour;
        int minute = (int)(remHour / MicrosecondsPerMinute);
        long remMin = remHour % MicrosecondsPerMinute;
        int second = (int)(remMin / MicrosecondsPerSecond);
        int microsecond = (int)(remMin % MicrosecondsPerSecond);
        return new SqlTimestamp(date, hour, minute, second, microsecond);
    }

    public long NormalizeFixedOffsetToUtc(SqlTimestamp local, int offsetMinutes)
    {
        ValidateOffsetMinutes(offsetMinutes);
        long localAsEpoch = ToEpochMicroseconds(local);
        Int128 utc = (Int128)localAsEpoch - ((Int128)offsetMinutes * MicrosecondsPerMinute);
        ValidateUtcRange(utc);
        return (long)utc;
    }

    public SqlTimestamp ApplyFixedOffset(long utcMicroseconds, int offsetMinutes)
    {
        ValidateUtcRange(utcMicroseconds);
        ValidateOffsetMinutes(offsetMinutes);
        Int128 localUs = (Int128)utcMicroseconds + ((Int128)offsetMinutes * MicrosecondsPerMinute);
        ValidateUtcRange(localUs);
        return FromEpochMicroseconds((long)localUs);
    }

    public int ParseOffsetMinutes(string offsetText)
    {
        if (!TryParseOffsetMinutes(offsetText, out int offsetMinutes, out string? error))
        {
            throw new StrataStorageException("ST3114", error ?? $"Deslocamento UTC inválido: '{offsetText}'.");
        }
        return offsetMinutes;
    }

    public bool TryParseOffsetMinutes(string offsetText, out int offsetMinutes, out string? error)
    {
        offsetMinutes = 0;
        error = null;
        if (string.IsNullOrWhiteSpace(offsetText))
        {
            error = "String de deslocamento UTC não pode ser vazia.";
            return false;
        }

        string trimmed = offsetText.Trim();
        if (FixedZoneAliases.TryGetValue(trimmed, out int aliasMinutes))
        {
            offsetMinutes = aliasMinutes;
            return true;
        }

        if (trimmed.StartsWith("UTC", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("GMT", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(3).Trim();
            if (trimmed.Length == 0)
            {
                offsetMinutes = 0;
                return true;
            }
        }

        char signChar = trimmed[0];
        if (signChar != '+' && signChar != '-')
        {
            error = $"Deslocamento UTC inválido: '{offsetText}'.";
            return false;
        }
        int sign = signChar == '-' ? -1 : 1;
        string digitsPart = trimmed.Substring(1);
        int hours;
        int minutes;

        if (digitsPart.Contains(':', StringComparison.Ordinal))
        {
            string[] parts = digitsPart.Split(':');
            if (parts.Length != 2 || parts[0].Length is < 1 or > 2 || parts[1].Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes))
            {
                error = $"Formato de offset UTC inválido: '{offsetText}'.";
                return false;
            }
        }
        else if (digitsPart.Length is 1 or 2)
        {
            if (!int.TryParse(digitsPart, NumberStyles.None, CultureInfo.InvariantCulture, out hours))
            {
                error = $"Formato de offset UTC inválido: '{offsetText}'.";
                return false;
            }
            minutes = 0;
        }
        else if (digitsPart.Length == 4)
        {
            if (!int.TryParse(digitsPart.Substring(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out hours) ||
                !int.TryParse(digitsPart.Substring(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out minutes))
            {
                error = $"Formato de offset UTC inválido: '{offsetText}'.";
                return false;
            }
        }
        else
        {
            error = $"Formato de offset UTC inválido: '{offsetText}'.";
            return false;
        }

        if (minutes < 0 || minutes > 59)
        {
            error = $"Minutos do offset fora de 00..59 em '{offsetText}'.";
            return false;
        }

        int total = sign * ((hours * 60) + minutes);
        if (total < MinOffsetMinutes || total > MaxOffsetMinutes)
        {
            error = $"Offset UTC '{total}' minutos fora do intervalo permitido [{MinOffsetMinutes}, {MaxOffsetMinutes}].";
            return false;
        }

        offsetMinutes = total;
        return true;
    }

    public string FormatOffset(int offsetMinutes, bool useZForZero = false)
    {
        ValidateOffsetMinutes(offsetMinutes);
        if (offsetMinutes == 0 && useZForZero)
        {
            return "Z";
        }
        char sign = offsetMinutes < 0 ? '-' : '+';
        int abs = Math.Abs(offsetMinutes);
        return $"{sign}{abs / 60:D2}:{abs % 60:D2}";
    }

    public bool TryResolveZone(string zoneOrOffset, out int? fixedOffsetMinutes, out TimeZoneInfo? timeZone)
    {
        fixedOffsetMinutes = null;
        timeZone = null;
        if (string.IsNullOrWhiteSpace(zoneOrOffset))
        {
            return false;
        }

        string trimmed = zoneOrOffset.Trim();
        if (FixedZoneAliases.TryGetValue(trimmed, out int aliasMinutes))
        {
            fixedOffsetMinutes = aliasMinutes;
            return true;
        }

        if (trimmed[0] is '+' or '-' ||
            ((trimmed.StartsWith("UTC", StringComparison.OrdinalIgnoreCase) ||
              trimmed.StartsWith("GMT", StringComparison.OrdinalIgnoreCase)) && trimmed.Length > 3))
        {
            if (TryParseOffsetMinutes(trimmed, out int parsedOffset, out _))
            {
                fixedOffsetMinutes = parsedOffset;
                return true;
            }
            return false;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(trimmed, out TimeZoneInfo? resolved))
        {
            timeZone = resolved;
            return true;
        }
        return false;
    }

    public ZonedConversionResult ToUtc(
        SqlTimestamp local,
        string zoneOrOffset,
        DstAmbiguousPolicy ambiguousPolicy = DstAmbiguousPolicy.PreferEarlier,
        DstGapPolicy gapPolicy = DstGapPolicy.ShiftForward)
    {
        if (!TryResolveZone(zoneOrOffset, out int? fixedOffset, out TimeZoneInfo? tz))
        {
            throw new StrataStorageException("ST3115", $"Fuso horário ou offset desconhecido: '{zoneOrOffset}'.");
        }

        if (fixedOffset.HasValue)
        {
            long utcUs = NormalizeFixedOffsetToUtc(local, fixedOffset.Value);
            return new ZonedConversionResult(local, utcUs, fixedOffset.Value, false, false, false);
        }

        if (tz is null)
        {
            throw new StrataStorageException("ST3115", $"Fuso horário ou offset desconhecido: '{zoneOrOffset}'.");
        }
        TimeZoneInfo zone = tz;
        DateTime localWholeSec = new(local.Year, local.Month, local.Day, local.Hour, local.Minute, local.Second, DateTimeKind.Unspecified);

        if (zone.IsInvalidTime(localWholeSec))
        {
            return ResolveGapToUtc(local, localWholeSec, zone, gapPolicy);
        }

        if (zone.IsAmbiguousTime(localWholeSec))
        {
            return ResolveAmbiguityToUtc(local, localWholeSec, zone, ambiguousPolicy);
        }

        TimeSpan offset = zone.GetUtcOffset(localWholeSec);
        int offsetMin = checked((int)(offset.Ticks / TimeSpan.TicksPerMinute));
        long resultUtc = NormalizeFixedOffsetToUtc(local, offsetMin);
        DateTime utcDt = DateTime.SpecifyKind(localWholeSec - offset, DateTimeKind.Utc);
        return new ZonedConversionResult(local, resultUtc, offsetMin, zone.IsDaylightSavingTime(utcDt), false, false);
    }

    public ZonedConversionResult FromUtc(long utcMicroseconds, string zoneOrOffset)
    {
        ValidateUtcRange(utcMicroseconds);
        if (!TryResolveZone(zoneOrOffset, out int? fixedOffset, out TimeZoneInfo? tz))
        {
            throw new StrataStorageException("ST3115", $"Fuso horário ou offset desconhecido: '{zoneOrOffset}'.");
        }

        if (fixedOffset.HasValue)
        {
            SqlTimestamp fixedLocal = ApplyFixedOffset(utcMicroseconds, fixedOffset.Value);
            return new ZonedConversionResult(fixedLocal, utcMicroseconds, fixedOffset.Value, false, false, false);
        }

        if (tz is null)
        {
            throw new StrataStorageException("ST3115", $"Fuso horário ou offset desconhecido: '{zoneOrOffset}'.");
        }
        TimeZoneInfo zone = tz;
        SqlTimestamp utcParts = FromEpochMicroseconds(utcMicroseconds);
        DateTime utcWholeSec = new(utcParts.Year, utcParts.Month, utcParts.Day, utcParts.Hour, utcParts.Minute, utcParts.Second, DateTimeKind.Utc);
        TimeSpan offset = zone.GetUtcOffset(utcWholeSec);
        int offsetMin = checked((int)(offset.Ticks / TimeSpan.TicksPerMinute));
        SqlTimestamp local = ApplyFixedOffset(utcMicroseconds, offsetMin);
        bool isDst = zone.IsDaylightSavingTime(utcWholeSec);
        return new ZonedConversionResult(local, utcMicroseconds, offsetMin, isDst, false, false);
    }

    public ZonedConversionResult ConvertBetweenZones(
        SqlTimestamp local,
        string sourceZone,
        string targetZone,
        DstAmbiguousPolicy ambiguousPolicy = DstAmbiguousPolicy.PreferEarlier,
        DstGapPolicy gapPolicy = DstGapPolicy.ShiftForward)
    {
        ZonedConversionResult utcStage = ToUtc(local, sourceZone, ambiguousPolicy, gapPolicy);
        ZonedConversionResult targetStage = FromUtc(utcStage.UtcMicroseconds, targetZone);
        return targetStage with
        {
            WasAmbiguous = utcStage.WasAmbiguous,
            WasGapAdjusted = utcStage.WasGapAdjusted
        };
    }

    private ZonedConversionResult ResolveAmbiguityToUtc(
        SqlTimestamp local,
        DateTime localWholeSec,
        TimeZoneInfo zone,
        DstAmbiguousPolicy policy)
    {
        if (policy == DstAmbiguousPolicy.ThrowError)
        {
            throw new StrataStorageException(
                "ST3113",
                $"Horário local '{local}' é ambíguo no fuso '{zone.Id}' devido à transição de fim do horário de verão.");
        }

        TimeSpan[] offsets = zone.GetAmbiguousTimeOffsets(localWholeSec);
        TimeSpan chosen = offsets[0];
        for (int i = 1; i < offsets.Length; i++)
        {
            if (policy == DstAmbiguousPolicy.PreferEarlier && offsets[i] > chosen)
            {
                chosen = offsets[i];
            }
            else if (policy == DstAmbiguousPolicy.PreferLater && offsets[i] < chosen)
            {
                chosen = offsets[i];
            }
        }

        int offsetMin = checked((int)(chosen.Ticks / TimeSpan.TicksPerMinute));
        long utcUs = NormalizeFixedOffsetToUtc(local, offsetMin);
        DateTime utcDt = DateTime.SpecifyKind(localWholeSec - chosen, DateTimeKind.Utc);
        return new ZonedConversionResult(local, utcUs, offsetMin, zone.IsDaylightSavingTime(utcDt), true, false);
    }

    private ZonedConversionResult ResolveGapToUtc(
        SqlTimestamp local,
        DateTime localWholeSec,
        TimeZoneInfo zone,
        DstGapPolicy policy)
    {
        if (policy == DstGapPolicy.ThrowError)
        {
            throw new StrataStorageException(
                "ST3112",
                $"Horário local '{local}' inexistente no fuso '{zone.Id}' devido à transição de início do horário de verão.");
        }

        long targetLocalTicks = localWholeSec.Ticks + (local.Microsecond * 10L);
        long lo = Math.Max(0L, localWholeSec.Ticks - (TimeSpan.TicksPerDay * 2L));
        long hi = Math.Min(DateTime.MaxValue.Ticks, localWholeSec.Ticks + (TimeSpan.TicksPerDay * 2L));

        while (lo < hi)
        {
            long mid = lo + ((hi - lo) >> 1);
            DateTime probeUtc = new(mid, DateTimeKind.Utc);
            long mappedLocalTicks = mid + zone.GetUtcOffset(probeUtc).Ticks;
            if (mappedLocalTicks >= targetLocalTicks)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1L;
            }
        }

        DateTime transitionUtc = new(lo, DateTimeKind.Utc);
        TimeSpan offsetAfter = zone.GetUtcOffset(transitionUtc);
        TimeSpan offsetBefore = lo > 0L ? zone.GetUtcOffset(new DateTime(lo - 1L, DateTimeKind.Utc)) : offsetAfter;
        TimeSpan gap = offsetAfter - offsetBefore;

        if (policy == DstGapPolicy.ClampToTransition)
        {
            long clampedUtcUs = ToEpochMicroseconds(new SqlTimestamp(
                transitionUtc.Year, transitionUtc.Month, transitionUtc.Day,
                transitionUtc.Hour, transitionUtc.Minute, transitionUtc.Second,
                (int)((transitionUtc.Ticks % TimeSpan.TicksPerSecond) / 10L)));
            int afterMin = checked((int)(offsetAfter.Ticks / TimeSpan.TicksPerMinute));
            SqlTimestamp clampedLocal = ApplyFixedOffset(clampedUtcUs, afterMin);
            return new ZonedConversionResult(clampedLocal, clampedUtcUs, afterMin, zone.IsDaylightSavingTime(transitionUtc), false, true);
        }

        int shiftedOffsetMin = checked((int)(offsetAfter.Ticks / TimeSpan.TicksPerMinute));
        Int128 shiftedLocalEpochUs = (Int128)ToEpochMicroseconds(local) + (gap.Ticks / 10L);
        ValidateUtcRange(shiftedLocalEpochUs);
        SqlTimestamp shiftedLocal = FromEpochMicroseconds((long)shiftedLocalEpochUs);
        long shiftedUtcUs = NormalizeFixedOffsetToUtc(shiftedLocal, shiftedOffsetMin);
        DateTime shiftedUtcDt = new(DateTime.UnixEpoch.Ticks + (shiftedUtcUs * 10L), DateTimeKind.Utc);
        return new ZonedConversionResult(shiftedLocal, shiftedUtcUs, shiftedOffsetMin, zone.IsDaylightSavingTime(shiftedUtcDt), false, true);
    }
}

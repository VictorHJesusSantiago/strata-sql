using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Temporal;

public enum DatePartField
{
    Millennium = 1,
    Century = 2,
    Decade = 3,
    Year = 4,
    IsoYear = 5,
    Quarter = 6,
    Month = 7,
    Week = 8,
    Day = 9,
    DayOfWeek = 10,
    IsoDayOfWeek = 11,
    DayOfYear = 12,
    Hour = 13,
    Minute = 14,
    Second = 15,
    Millisecond = 16,
    Microsecond = 17,
    Epoch = 18,
    Timezone = 19,
    TimezoneHour = 20,
    TimezoneMinute = 21
}

/// <summary>
/// Implementa funções SQL EXTRACT / DATE_PART, DATE_TRUNC e DATE_BIN sobre datas,
/// timestamps UTC ou com fuso horário e intervalos temporais.
/// </summary>
public sealed class DatePartExtractor
{
    private static readonly Dictionary<string, DatePartField> FieldAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["millennium"] = DatePartField.Millennium,
        ["millennia"] = DatePartField.Millennium,
        ["century"] = DatePartField.Century,
        ["centuries"] = DatePartField.Century,
        ["decade"] = DatePartField.Decade,
        ["decades"] = DatePartField.Decade,
        ["year"] = DatePartField.Year,
        ["years"] = DatePartField.Year,
        ["yr"] = DatePartField.Year,
        ["y"] = DatePartField.Year,
        ["isoyear"] = DatePartField.IsoYear,
        ["quarter"] = DatePartField.Quarter,
        ["qtr"] = DatePartField.Quarter,
        ["month"] = DatePartField.Month,
        ["months"] = DatePartField.Month,
        ["mon"] = DatePartField.Month,
        ["mons"] = DatePartField.Month,
        ["week"] = DatePartField.Week,
        ["weeks"] = DatePartField.Week,
        ["w"] = DatePartField.Week,
        ["day"] = DatePartField.Day,
        ["days"] = DatePartField.Day,
        ["d"] = DatePartField.Day,
        ["dow"] = DatePartField.DayOfWeek,
        ["dayofweek"] = DatePartField.DayOfWeek,
        ["isodow"] = DatePartField.IsoDayOfWeek,
        ["doy"] = DatePartField.DayOfYear,
        ["dayofyear"] = DatePartField.DayOfYear,
        ["hour"] = DatePartField.Hour,
        ["hours"] = DatePartField.Hour,
        ["hr"] = DatePartField.Hour,
        ["minute"] = DatePartField.Minute,
        ["minutes"] = DatePartField.Minute,
        ["min"] = DatePartField.Minute,
        ["second"] = DatePartField.Second,
        ["seconds"] = DatePartField.Second,
        ["sec"] = DatePartField.Second,
        ["millisecond"] = DatePartField.Millisecond,
        ["milliseconds"] = DatePartField.Millisecond,
        ["ms"] = DatePartField.Millisecond,
        ["microsecond"] = DatePartField.Microsecond,
        ["microseconds"] = DatePartField.Microsecond,
        ["us"] = DatePartField.Microsecond,
        ["epoch"] = DatePartField.Epoch,
        ["timezone"] = DatePartField.Timezone,
        ["tz"] = DatePartField.Timezone,
        ["timezone_hour"] = DatePartField.TimezoneHour,
        ["timezone_minute"] = DatePartField.TimezoneMinute
    };

    private readonly DateCalendarEngine _calendar;
    private readonly TimestampUtcConverter _utcConverter;

    public DatePartExtractor()
        : this(new DateCalendarEngine(), new TimestampUtcConverter())
    {
    }

    public DatePartExtractor(DateCalendarEngine calendar, TimestampUtcConverter utcConverter)
    {
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _utcConverter = utcConverter ?? throw new ArgumentNullException(nameof(utcConverter));
    }

    public DatePartField ParseFieldName(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new StrataStorageException("ST3140", "Nome de campo temporal para EXTRACT/DATE_TRUNC não pode ser vazio.");
        }
        if (!FieldAliases.TryGetValue(fieldName.Trim(), out DatePartField field))
        {
            throw new StrataStorageException("ST3140", $"Campo temporal desconhecido: '{fieldName}'.");
        }
        return field;
    }

    public double Extract(string fieldName, SqlDate date) => Extract(ParseFieldName(fieldName), date);

    public double Extract(DatePartField field, SqlDate date)
    {
        DateCalendarEngine.ValidateDate(date.Year, date.Month, date.Day);
        return field switch
        {
            DatePartField.Millennium => ((date.Year - 1) / 1000) + 1,
            DatePartField.Century => ((date.Year - 1) / 100) + 1,
            DatePartField.Decade => date.Year / 10,
            DatePartField.Year => date.Year,
            DatePartField.IsoYear => _calendar.GetIsoWeek(date).IsoYear,
            DatePartField.Quarter => _calendar.GetQuarter(date),
            DatePartField.Month => date.Month,
            DatePartField.Week => _calendar.GetIsoWeek(date).IsoWeek,
            DatePartField.Day => date.Day,
            DatePartField.DayOfWeek => (int)_calendar.GetDayOfWeek(date),
            DatePartField.IsoDayOfWeek => _calendar.GetIsoDayOfWeek(date),
            DatePartField.DayOfYear => _calendar.GetDayOfYear(date),
            DatePartField.Epoch => DateCalendarEngine.ToUnixDays(date) * 86_400.0,
            DatePartField.Hour or DatePartField.Minute or DatePartField.Second or
            DatePartField.Millisecond or DatePartField.Microsecond =>
                throw new StrataStorageException("ST3141", $"Campo horário '{field}' não pode ser extraído de SqlDate."),
            DatePartField.Timezone or DatePartField.TimezoneHour or DatePartField.TimezoneMinute =>
                throw new StrataStorageException("ST3142", $"Campo de fuso horário '{field}' não existe em SqlDate."),
            _ => throw new StrataStorageException("ST3140", $"Campo temporal não suportado: '{field}'.")
        };
    }

    public double Extract(string fieldName, SqlTimestamp timestamp) => Extract(ParseFieldName(fieldName), timestamp);

    public double Extract(DatePartField field, SqlTimestamp timestamp)
    {
        if (field is DatePartField.Timezone or DatePartField.TimezoneHour or DatePartField.TimezoneMinute)
        {
            throw new StrataStorageException(
                "ST3142",
                $"Campo de fuso horário '{field}' não existe em TIMESTAMP sem fuso horário.");
        }
        return ExtractTimestampParts(field, timestamp, _utcConverter.ToEpochMicroseconds(timestamp));
    }

    public double Extract(DatePartField field, long utcMicroseconds, int offsetMinutes = 0)
    {
        TimestampUtcConverter.ValidateUtcRange(utcMicroseconds);
        TimestampUtcConverter.ValidateOffsetMinutes(offsetMinutes);
        if (field == DatePartField.Timezone)
        {
            return offsetMinutes * 60.0;
        }
        if (field == DatePartField.TimezoneHour)
        {
            return offsetMinutes / 60;
        }
        if (field == DatePartField.TimezoneMinute)
        {
            return offsetMinutes % 60;
        }
        SqlTimestamp local = _utcConverter.ApplyFixedOffset(utcMicroseconds, offsetMinutes);
        return ExtractTimestampParts(field, local, utcMicroseconds);
    }

    public double ExtractInZone(DatePartField field, long utcMicroseconds, string zoneOrOffset)
    {
        ZonedConversionResult zoned = _utcConverter.FromUtc(utcMicroseconds, zoneOrOffset);
        return Extract(field, utcMicroseconds, zoned.OffsetMinutes);
    }

    public double Extract(DatePartField field, SqlInterval interval)
    {
        long totalUs = interval.Microseconds;
        return field switch
        {
            DatePartField.Millennium => (interval.Months / 12) / 1000,
            DatePartField.Century => (interval.Months / 12) / 100,
            DatePartField.Decade => (interval.Months / 12) / 10,
            DatePartField.Year => interval.Months / 12,
            DatePartField.Quarter => (int)(((Math.Abs((long)interval.Months) % 12L) / 3L + 1L) * (interval.Months < 0 ? -1L : 1L)),
            DatePartField.Month => interval.Months % 12,
            DatePartField.Day => interval.Days,
            DatePartField.Hour => totalUs / TimestampUtcConverter.MicrosecondsPerHour,
            DatePartField.Minute => (totalUs / TimestampUtcConverter.MicrosecondsPerMinute) % 60,
            DatePartField.Second => (totalUs % TimestampUtcConverter.MicrosecondsPerMinute) / (double)TimestampUtcConverter.MicrosecondsPerSecond,
            DatePartField.Millisecond => (totalUs % TimestampUtcConverter.MicrosecondsPerMinute) / 1_000.0,
            DatePartField.Microsecond => totalUs % TimestampUtcConverter.MicrosecondsPerMinute,
            DatePartField.Epoch =>
                (interval.Months * 30.0 * 86_400.0)
                + (interval.Days * 86_400.0)
                + (totalUs / (double)TimestampUtcConverter.MicrosecondsPerSecond),
            DatePartField.IsoYear or DatePartField.Week or DatePartField.DayOfWeek or
            DatePartField.IsoDayOfWeek or DatePartField.DayOfYear or
            DatePartField.Timezone or DatePartField.TimezoneHour or DatePartField.TimezoneMinute =>
                throw new StrataStorageException("ST3143", $"Campo '{field}' não é aplicável a SqlInterval."),
            _ => throw new StrataStorageException("ST3140", $"Campo temporal não suportado: '{field}'.")
        };
    }

    public SqlTimestamp DateTrunc(string precisionName, SqlTimestamp timestamp) =>
        DateTrunc(ParseFieldName(precisionName), timestamp);

    public SqlTimestamp DateTrunc(DatePartField precision, SqlTimestamp timestamp)
    {
        DateCalendarEngine.ValidateDate(timestamp.Year, timestamp.Month, timestamp.Day);
        TimestampUtcConverter.ValidateTimeParts(timestamp.Hour, timestamp.Minute, timestamp.Second, timestamp.Microsecond);

        switch (precision)
        {
            case DatePartField.Millennium:
                int milStart = (((timestamp.Year - 1) / 1000) * 1000) + 1;
                return new SqlTimestamp(milStart, 1, 1, 0, 0, 0, 0);
            case DatePartField.Century:
                int cenStart = (((timestamp.Year - 1) / 100) * 100) + 1;
                return new SqlTimestamp(cenStart, 1, 1, 0, 0, 0, 0);
            case DatePartField.Decade:
                int decStart = Math.Max(1, (timestamp.Year / 10) * 10);
                return new SqlTimestamp(decStart, 1, 1, 0, 0, 0, 0);
            case DatePartField.Year:
                return new SqlTimestamp(timestamp.Year, 1, 1, 0, 0, 0, 0);
            case DatePartField.Quarter:
                SqlDate qStart = _calendar.StartOfQuarter(timestamp.Date);
                return new SqlTimestamp(qStart, 0, 0, 0, 0);
            case DatePartField.Month:
                return new SqlTimestamp(timestamp.Year, timestamp.Month, 1, 0, 0, 0, 0);
            case DatePartField.Week:
                int isoDow = _calendar.GetIsoDayOfWeek(timestamp.Date);
                SqlDate monday = _calendar.AddDays(timestamp.Date, -(isoDow - 1));
                return new SqlTimestamp(monday, 0, 0, 0, 0);
            case DatePartField.Day:
                return new SqlTimestamp(timestamp.Date, 0, 0, 0, 0);
            case DatePartField.Hour:
                return new SqlTimestamp(timestamp.Date, timestamp.Hour, 0, 0, 0);
            case DatePartField.Minute:
                return new SqlTimestamp(timestamp.Date, timestamp.Hour, timestamp.Minute, 0, 0);
            case DatePartField.Second:
                return new SqlTimestamp(timestamp.Date, timestamp.Hour, timestamp.Minute, timestamp.Second, 0);
            case DatePartField.Millisecond:
                int truncMs = (timestamp.Microsecond / 1_000) * 1_000;
                return new SqlTimestamp(timestamp.Date, timestamp.Hour, timestamp.Minute, timestamp.Second, truncMs);
            case DatePartField.Microsecond:
                return timestamp;
            default:
                throw new StrataStorageException(
                    "ST3144",
                    $"Precisão '{precision}' não é suportada em DATE_TRUNC.");
        }
    }

    public long DateTruncUtc(DatePartField precision, long utcMicroseconds)
    {
        SqlTimestamp ts = _utcConverter.FromEpochMicroseconds(utcMicroseconds);
        return _utcConverter.ToEpochMicroseconds(DateTrunc(precision, ts));
    }

    public long DateTruncInZone(
        DatePartField precision,
        long utcMicroseconds,
        string zoneOrOffset,
        DstAmbiguousPolicy ambiguousPolicy = DstAmbiguousPolicy.PreferEarlier,
        DstGapPolicy gapPolicy = DstGapPolicy.ShiftForward)
    {
        ZonedConversionResult local = _utcConverter.FromUtc(utcMicroseconds, zoneOrOffset);
        SqlTimestamp truncatedLocal = DateTrunc(precision, local.LocalTimestamp);
        return _utcConverter.ToUtc(truncatedLocal, zoneOrOffset, ambiguousPolicy, gapPolicy).UtcMicroseconds;
    }

    public long DateBin(SqlInterval stride, long utcMicroseconds, long originUtcMicroseconds = 0L)
    {
        TimestampUtcConverter.ValidateUtcRange(utcMicroseconds);
        TimestampUtcConverter.ValidateUtcRange(originUtcMicroseconds);
        if (stride.Months != 0)
        {
            throw new StrataStorageException(
                "ST3145",
                "DATE_BIN não suporta stride com meses ou anos variáveis.");
        }

        Int128 strideUs = ((Int128)stride.Days * TimestampUtcConverter.MicrosecondsPerDay) + stride.Microseconds;
        if (strideUs <= 0)
        {
            throw new StrataStorageException(
                "ST3146",
                "Stride de DATE_BIN deve ser estritamente positivo.");
        }

        Int128 diff = (Int128)utcMicroseconds - originUtcMicroseconds;
        Int128 bucket = FloorDiv128(diff, strideUs);
        Int128 binned = originUtcMicroseconds + (bucket * strideUs);
        TimestampUtcConverter.ValidateUtcRange(binned);
        return (long)binned;
    }

    private double ExtractTimestampParts(DatePartField field, SqlTimestamp ts, long utcMicroseconds)
    {
        return field switch
        {
            DatePartField.Hour => ts.Hour,
            DatePartField.Minute => ts.Minute,
            DatePartField.Second => ts.Second + (ts.Microsecond / (double)TimestampUtcConverter.MicrosecondsPerSecond),
            DatePartField.Millisecond => (ts.Second * 1_000.0) + (ts.Microsecond / 1_000.0),
            DatePartField.Microsecond => (ts.Second * 1_000_000.0) + ts.Microsecond,
            DatePartField.Epoch => utcMicroseconds / (double)TimestampUtcConverter.MicrosecondsPerSecond,
            _ => Extract(field, ts.Date)
        };
    }

    private static Int128 FloorDiv128(Int128 dividend, Int128 divisor)
    {
        Int128 quotient = dividend / divisor;
        Int128 remainder = dividend % divisor;
        if (remainder != 0 && ((remainder < 0) ^ (divisor < 0)))
        {
            quotient--;
        }
        return quotient;
    }
}

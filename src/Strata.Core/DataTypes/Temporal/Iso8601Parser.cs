using System;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Temporal;

public enum TemporalFormatKind
{
    CalendarDate = 1,
    BasicDate = 2,
    WeekDate = 3,
    OrdinalDate = 4,
    TimeOnly = 5,
    TimestampNaive = 6,
    TimestampWithOffset = 7,
    Duration = 8
}

/// <summary>
/// Hora SQL sem data (TIME WITHOUT TIME ZONE), com precisão de microssegundos.
/// </summary>
public readonly record struct SqlTime : IComparable<SqlTime>
{
    public static readonly SqlTime Midnight = new(0, 0, 0, 0);

    public int Hour { get; }
    public int Minute { get; }
    public int Second { get; }
    public int Microsecond { get; }

    public SqlTime(int hour, int minute, int second, int microsecond = 0)
    {
        TimestampUtcConverter.ValidateTimeParts(hour, minute, second, microsecond);
        Hour = hour;
        Minute = minute;
        Second = second;
        Microsecond = microsecond;
    }

    public long TotalMicroseconds =>
        (((Hour * 60L) + Minute) * 60L + Second) * TimestampUtcConverter.MicrosecondsPerSecond + Microsecond;

    public int CompareTo(SqlTime other) => TotalMicroseconds.CompareTo(other.TotalMicroseconds);

    public string ToIsoString(bool includeFractionalIfZero = false)
    {
        if (Microsecond == 0 && !includeFractionalIfZero)
        {
            return $"{Hour:D2}:{Minute:D2}:{Second:D2}";
        }
        return $"{Hour:D2}:{Minute:D2}:{Second:D2}.{Microsecond:D6}";
    }

    public override string ToString() => ToIsoString();
}

public readonly record struct ParsedIsoTimestamp(
    SqlDate Date,
    SqlTime Time,
    int? OffsetMinutes,
    bool HasTimezone,
    long? UtcMicroseconds,
    TemporalFormatKind FormatKind)
{
    public SqlTimestamp ToSqlTimestamp() =>
        new(Date.Year, Date.Month, Date.Day, Time.Hour, Time.Minute, Time.Second, Time.Microsecond);
}

/// <summary>
/// Analisador léxico estrito ISO-8601 (datas calendáricas/básicas/semana/ordinais,
/// horários, timestamps com ou sem offset e durações PnYnMnDTnHnMnS / PnW).
/// </summary>
public sealed class Iso8601Parser
{
    private readonly DateCalendarEngine _calendar;
    private readonly TimestampUtcConverter _utcConverter;

    public Iso8601Parser()
        : this(new DateCalendarEngine(), new TimestampUtcConverter())
    {
    }

    public Iso8601Parser(DateCalendarEngine calendar, TimestampUtcConverter utcConverter)
    {
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _utcConverter = utcConverter ?? throw new ArgumentNullException(nameof(utcConverter));
    }

    public bool TryParseDate(string input, out SqlDate date, out TemporalFormatKind formatKind, out string? error)
    {
        date = default;
        formatKind = TemporalFormatKind.CalendarDate;
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Data ISO-8601 não pode ser vazia.";
            return false;
        }
        return TryParseDateSpan(input.AsSpan().Trim(), out date, out formatKind, out error);
    }

    public SqlDate ParseDate(string input)
    {
        if (!TryParseDate(input, out SqlDate date, out _, out string? error))
        {
            throw new StrataStorageException("ST3131", error ?? "Formato de data ISO-8601 inválido.");
        }
        return date;
    }

    public bool TryParseTime(string input, out SqlTime time, out string? error)
    {
        time = default;
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Horário ISO-8601 não pode ser vazio.";
            return false;
        }
        return TryParseTimeSpan(input.AsSpan().Trim(), out time, out error);
    }

    public SqlTime ParseTime(string input)
    {
        if (!TryParseTime(input, out SqlTime time, out string? error))
        {
            throw new StrataStorageException("ST3132", error ?? "Formato de horário ISO-8601 inválido.");
        }
        return time;
    }

    public bool TryParseTimestamp(string input, out ParsedIsoTimestamp result, out string? error)
    {
        result = default;
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Timestamp ISO-8601 não pode ser vazio.";
            return false;
        }

        ReadOnlySpan<char> span = input.AsSpan().Trim();
        int sepIdx = -1;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c is 'T' or 't' or ' ')
            {
                sepIdx = i;
                break;
            }
        }

        if (sepIdx <= 0 || sepIdx + 1 >= span.Length)
        {
            error = $"Separador de data/hora ('T' ou espaço) ausente em '{input}'.";
            return false;
        }

        ReadOnlySpan<char> datePart = span.Slice(0, sepIdx);
        ReadOnlySpan<char> timeAndTzPart = span.Slice(sepIdx + 1);

        if (!TryParseDateSpan(datePart, out SqlDate date, out _, out error))
        {
            return false;
        }

        if (!TrySplitTimeAndOffset(timeAndTzPart, out ReadOnlySpan<char> timePart, out int? offsetMinutes, out error))
        {
            return false;
        }

        if (!TryParseTimeSpan(timePart, out SqlTime time, out error))
        {
            return false;
        }

        bool hasTz = offsetMinutes.HasValue;
        long? utcUs = null;
        if (offsetMinutes is int resolvedOffsetMinutes)
        {
            try
            {
                SqlTimestamp local = new(date, time.Hour, time.Minute, time.Second, time.Microsecond);
                utcUs = _utcConverter.NormalizeFixedOffsetToUtc(local, resolvedOffsetMinutes);
            }
            catch (StrataStorageException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        result = new ParsedIsoTimestamp(
            date,
            time,
            offsetMinutes,
            hasTz,
            utcUs,
            hasTz ? TemporalFormatKind.TimestampWithOffset : TemporalFormatKind.TimestampNaive);
        return true;
    }

    public ParsedIsoTimestamp ParseTimestamp(string input)
    {
        if (!TryParseTimestamp(input, out ParsedIsoTimestamp result, out string? error))
        {
            throw new StrataStorageException("ST3133", error ?? "Formato de timestamp ISO-8601 inválido.");
        }
        return result;
    }

    public bool TryParseDuration(string input, out SqlInterval interval, out string? error)
    {
        return TryParseDurationCore(input, out interval, out error);
    }

    public SqlInterval ParseDuration(string input)
    {
        if (!TryParseDuration(input, out SqlInterval interval, out string? error))
        {
            throw new StrataStorageException("ST3134", error ?? "Formato de duração ISO-8601 inválido.");
        }
        return interval;
    }

    public string FormatTimestampOffset(long utcMicroseconds, int offsetMinutes)
    {
        SqlTimestamp local = _utcConverter.ApplyFixedOffset(utcMicroseconds, offsetMinutes);
        string offset = _utcConverter.FormatOffset(offsetMinutes, useZForZero: true);
        return local.ToIsoString(includeFractionalIfZero: local.Microsecond != 0) + offset;
    }

    public string FormatWeekDate(SqlDate date)
    {
        IsoWeekDate week = _calendar.GetIsoWeek(date);
        return $"{week.IsoYear:D4}-W{week.IsoWeek:D2}-{week.IsoDayOfWeek}";
    }

    public string FormatOrdinalDate(SqlDate date)
    {
        int doy = _calendar.GetDayOfYear(date);
        return $"{date.Year:D4}-{doy:D3}";
    }

    public static string FormatIsoDuration(SqlInterval interval)
    {
        if (interval == SqlInterval.Zero)
        {
            return "PT0S";
        }
        bool allNonPositive = interval.Months <= 0 && interval.Days <= 0 && interval.Microseconds <= 0;
        int sign = allNonPositive ? -1 : 1;
        int months = interval.Months * sign;
        int days = interval.Days * sign;
        long us = interval.Microseconds * sign;

        if (months < 0 || days < 0 || us < 0)
        {
            throw new StrataStorageException("ST3134", "Duração ISO-8601 não permite componentes com sinais mistos.");
        }

        int years = months / 12;
        int remMonths = months % 12;
        long hours = us / TimestampUtcConverter.MicrosecondsPerHour;
        long remH = us % TimestampUtcConverter.MicrosecondsPerHour;
        long minutes = remH / TimestampUtcConverter.MicrosecondsPerMinute;
        long remM = remH % TimestampUtcConverter.MicrosecondsPerMinute;
        long seconds = remM / TimestampUtcConverter.MicrosecondsPerSecond;
        long frac = remM % TimestampUtcConverter.MicrosecondsPerSecond;

        System.Text.StringBuilder sb = new();
        if (sign < 0) sb.Append('-');
        sb.Append('P');
        if (years > 0) sb.Append(years).Append('Y');
        if (remMonths > 0) sb.Append(remMonths).Append('M');
        if (days > 0) sb.Append(days).Append('D');
        if (hours > 0 || minutes > 0 || seconds > 0 || frac > 0)
        {
            sb.Append('T');
            if (hours > 0) sb.Append(hours).Append('H');
            if (minutes > 0) sb.Append(minutes).Append('M');
            if (seconds > 0 || frac > 0)
            {
                sb.Append(seconds);
                if (frac > 0)
                {
                    sb.Append('.').Append($"{frac:D6}".TrimEnd('0'));
                }
                sb.Append('S');
            }
        }
        return sb.ToString();
    }

    internal static bool TryParseSecondsWithFraction(ReadOnlySpan<char> span, out int wholeSeconds, out int microseconds)
    {
        wholeSeconds = 0;
        microseconds = 0;
        if (span.Length == 0)
        {
            return false;
        }
        int dotIdx = span.IndexOfAny('.', ',');
        ReadOnlySpan<char> intPart = dotIdx >= 0 ? span.Slice(0, dotIdx) : span;
        if (!TryParseExactDigits(intPart, 1, 2, out wholeSeconds))
        {
            return false;
        }
        if (dotIdx < 0)
        {
            return true;
        }
        ReadOnlySpan<char> fracPart = span.Slice(dotIdx + 1);
        if (fracPart.Length == 0 || fracPart.Length > 9)
        {
            return false;
        }
        int scaled = 0;
        for (int i = 0; i < 6; i++)
        {
            int digit = 0;
            if (i < fracPart.Length)
            {
                char ch = fracPart[i];
                if (ch < '0' || ch > '9')
                {
                    return false;
                }
                digit = ch - '0';
            }
            scaled = (scaled * 10) + digit;
        }
        for (int i = 6; i < fracPart.Length; i++)
        {
            if (fracPart[i] < '0' || fracPart[i] > '9')
            {
                return false;
            }
        }
        microseconds = scaled;
        return true;
    }

    internal static bool TryParseDurationCore(string input, out SqlInterval interval, out string? error)
    {
        interval = SqlInterval.Zero;
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Duração ISO-8601 não pode ser vazia.";
            return false;
        }

        ReadOnlySpan<char> span = input.AsSpan().Trim();
        int sign = 1;
        if (span[0] == '-' || span[0] == '+')
        {
            sign = span[0] == '-' ? -1 : 1;
            span = span.Slice(1);
        }
        if (span.Length < 2 || (span[0] != 'P' && span[0] != 'p'))
        {
            error = $"Duração ISO-8601 deve iniciar com 'P': '{input}'.";
            return false;
        }

        ReadOnlySpan<char> body = span.Slice(1);
        if (body.Length >= 2 && (body[body.Length - 1] == 'W' || body[body.Length - 1] == 'w'))
        {
            if (!TryParseUnsignedLong(body.Slice(0, body.Length - 1), out ulong weeks))
            {
                error = $"Contagem de semanas inválida na duração '{input}'.";
                return false;
            }
            Int128 weekDays = (Int128)weeks * 7L * sign;
            if (weekDays < int.MinValue || weekDays > int.MaxValue)
            {
                error = "Overflow ao converter semanas para dias na duração ISO-8601.";
                return false;
            }
            interval = new SqlInterval(0, (int)weekDays, 0L);
            return true;
        }

        bool inTimeSection = false;
        int dateStage = 0;
        int timeStage = 0;
        bool hasAnyElement = false;
        bool hasTimeElementAfterT = false;
        Int128 totalMonths = 0;
        Int128 totalDays = 0;
        Int128 totalUs = 0;

        int pos = 0;
        while (pos < body.Length)
        {
            char c = body[pos];
            if (c is 'T' or 't')
            {
                if (inTimeSection)
                {
                    error = $"Delimitador 'T' duplicado na duração '{input}'.";
                    return false;
                }
                inTimeSection = true;
                pos++;
                continue;
            }

            int numStart = pos;
            while (pos < body.Length && ((body[pos] >= '0' && body[pos] <= '9') || body[pos] is '.' or ','))
            {
                pos++;
            }
            if (pos == numStart || pos >= body.Length)
            {
                error = $"Designador de unidade ausente ou número malformado na duração '{input}'.";
                return false;
            }

            ReadOnlySpan<char> numSpan = body.Slice(numStart, pos - numStart);
            char unit = char.ToUpperInvariant(body[pos]);
            pos++;
            hasAnyElement = true;

            if (!inTimeSection)
            {
                if (!TryParseUnsignedLong(numSpan, out ulong val))
                {
                    error = $"Valor inteiro inválido '{numSpan.ToString()}' para componente '{unit}'.";
                    return false;
                }
                int stage = unit switch { 'Y' => 1, 'M' => 2, 'D' => 3, _ => 0 };
                if (stage == 0 || stage <= dateStage)
                {
                    error = $"Componente de data '{unit}' inválido ou fora de ordem na duração '{input}'.";
                    return false;
                }
                dateStage = stage;
                if (unit == 'Y') totalMonths += (Int128)val * 12L;
                else if (unit == 'M') totalMonths += val;
                else totalDays += val;
            }
            else
            {
                hasTimeElementAfterT = true;
                int stage = unit switch { 'H' => 1, 'M' => 2, 'S' => 3, _ => 0 };
                if (stage == 0 || stage <= timeStage)
                {
                    error = $"Componente de tempo '{unit}' inválido ou fora de ordem na duração '{input}'.";
                    return false;
                }
                timeStage = stage;
                if (unit == 'S')
                {
                    if (!TryParseDecimalSeconds(numSpan, out ulong sec, out int fracUs))
                    {
                        error = $"Segundos inválidos '{numSpan.ToString()}' na duração '{input}'.";
                        return false;
                    }
                    totalUs += ((Int128)sec * TimestampUtcConverter.MicrosecondsPerSecond) + fracUs;
                }
                else
                {
                    if (!TryParseUnsignedLong(numSpan, out ulong val))
                    {
                        error = $"Valor inteiro inválido '{numSpan.ToString()}' para componente '{unit}'.";
                        return false;
                    }
                    long factor = unit == 'H' ? TimestampUtcConverter.MicrosecondsPerHour : TimestampUtcConverter.MicrosecondsPerMinute;
                    totalUs += (Int128)val * factor;
                }
            }
        }

        if (!hasAnyElement || (inTimeSection && !hasTimeElementAfterT))
        {
            error = $"Duração ISO-8601 vazia ou terminada em 'T': '{input}'.";
            return false;
        }

        totalMonths *= sign;
        totalDays *= sign;
        totalUs *= sign;

        if (totalMonths < int.MinValue || totalMonths > int.MaxValue ||
            totalDays < int.MinValue || totalDays > int.MaxValue ||
            totalUs < long.MinValue || totalUs > long.MaxValue)
        {
            error = $"Overflow ao materializar duração '{input}'.";
            return false;
        }

        interval = new SqlInterval((int)totalMonths, (int)totalDays, (long)totalUs);
        return true;
    }

    private bool TryParseDateSpan(ReadOnlySpan<char> span, out SqlDate date, out TemporalFormatKind formatKind, out string? error)
    {
        date = default;
        formatKind = TemporalFormatKind.CalendarDate;
        error = null;

        try
        {
            if (span.Length == 10 && span[4] == '-' && span[7] == '-')
            {
                if (span[5] is 'W' or 'w' || span[8] == '-')
                {
                    error = $"Data calendárica inválida: '{span.ToString()}'.";
                    return false;
                }
                if (!TryParseExactDigits(span.Slice(0, 4), 4, 4, out int y) ||
                    !TryParseExactDigits(span.Slice(5, 2), 2, 2, out int m) ||
                    !TryParseExactDigits(span.Slice(8, 2), 2, 2, out int d))
                {
                    error = $"Dígitos inválidos em data '{span.ToString()}'.";
                    return false;
                }
                date = new SqlDate(y, m, d);
                formatKind = TemporalFormatKind.CalendarDate;
                return true;
            }

            if (span.Length == 10 && span[4] == '-' && (span[5] is 'W' or 'w') && span[8] == '-')
            {
                if (!TryParseExactDigits(span.Slice(0, 4), 4, 4, out int isoYear) ||
                    !TryParseExactDigits(span.Slice(6, 2), 2, 2, out int isoWeek) ||
                    !TryParseExactDigits(span.Slice(9, 1), 1, 1, out int isoDow))
                {
                    error = $"Dígitos inválidos em data de semana ISO '{span.ToString()}'.";
                    return false;
                }
                date = _calendar.FromIsoWeek(isoYear, isoWeek, isoDow);
                formatKind = TemporalFormatKind.WeekDate;
                return true;
            }

            if (span.Length == 8 && span[4] == '-')
            {
                if (!TryParseExactDigits(span.Slice(0, 4), 4, 4, out int y) ||
                    !TryParseExactDigits(span.Slice(5, 3), 3, 3, out int doy))
                {
                    error = $"Dígitos inválidos em data ordinal '{span.ToString()}'.";
                    return false;
                }
                date = FromOrdinalDate(y, doy);
                formatKind = TemporalFormatKind.OrdinalDate;
                return true;
            }

            if (span.Length == 8 && (span[4] is 'W' or 'w'))
            {
                if (!TryParseExactDigits(span.Slice(0, 4), 4, 4, out int isoYear) ||
                    !TryParseExactDigits(span.Slice(5, 2), 2, 2, out int isoWeek) ||
                    !TryParseExactDigits(span.Slice(7, 1), 1, 1, out int isoDow))
                {
                    error = $"Dígitos inválidos em data básica de semana ISO '{span.ToString()}'.";
                    return false;
                }
                date = _calendar.FromIsoWeek(isoYear, isoWeek, isoDow);
                formatKind = TemporalFormatKind.WeekDate;
                return true;
            }

            if (span.Length == 8 && TryParseExactDigits(span, 8, 8, out _))
            {
                int y = ParseAsciiInt(span.Slice(0, 4));
                int m = ParseAsciiInt(span.Slice(4, 2));
                int d = ParseAsciiInt(span.Slice(6, 2));
                date = new SqlDate(y, m, d);
                formatKind = TemporalFormatKind.BasicDate;
                return true;
            }

            if (span.Length == 7 && TryParseExactDigits(span, 7, 7, out _))
            {
                int y = ParseAsciiInt(span.Slice(0, 4));
                int doy = ParseAsciiInt(span.Slice(4, 3));
                date = FromOrdinalDate(y, doy);
                formatKind = TemporalFormatKind.OrdinalDate;
                return true;
            }
        }
        catch (StrataStorageException ex)
        {
            error = ex.Message;
            return false;
        }

        error = $"Formato de data ISO-8601 não reconhecido: '{span.ToString()}'.";
        return false;
    }

    private static SqlDate FromOrdinalDate(int year, int dayOfYear)
    {
        int maxDays = DateCalendarEngine.GetDaysInYear(year);
        if (dayOfYear < 1 || dayOfYear > maxDays)
        {
            throw new StrataStorageException(
                "ST3131",
                $"Dia ordinal '{dayOfYear}' inválido para o ano {year:D4} (máximo {maxDays}).");
        }
        long jan1 = DateCalendarEngine.DaysFromCivil(year, 1, 1);
        return DateCalendarEngine.CivilFromDays(jan1 + dayOfYear - 1);
    }

    private static bool TryParseTimeSpan(ReadOnlySpan<char> span, out SqlTime time, out string? error)
    {
        time = default;
        error = null;
        if (span.Length < 4)
        {
            error = $"Horário ISO-8601 muito curto: '{span.ToString()}'.";
            return false;
        }

        int hour;
        int minute;
        int second = 0;
        int microsecond = 0;

        if (span.Contains(':'))
        {
            if (span.Length < 5 || span[2] != ':')
            {
                error = $"Formato de horário ISO-8601 inválido: '{span.ToString()}'.";
                return false;
            }
            if (!TryParseExactDigits(span.Slice(0, 2), 2, 2, out hour) ||
                !TryParseExactDigits(span.Slice(3, 2), 2, 2, out minute))
            {
                error = $"Hora ou minuto inválido em '{span.ToString()}'.";
                return false;
            }
            if (span.Length > 5)
            {
                if (span[5] != ':' || span.Length < 8)
                {
                    error = $"Segundos malformados em '{span.ToString()}'.";
                    return false;
                }
                if (!TryParseSecondsWithFraction(span.Slice(6), out second, out microsecond) || span.Slice(6).Length < 2 ||
                    (span.Slice(6).IndexOfAny('.', ',') is >= 0 and not 2) ||
                    (span.Slice(6).IndexOfAny('.', ',') < 0 && span.Slice(6).Length != 2))
                {
                    error = $"Segundos ou fração inválidos em '{span.ToString()}'.";
                    return false;
                }
            }
        }
        else
        {
            if (!TryParseExactDigits(span.Slice(0, 2), 2, 2, out hour) ||
                !TryParseExactDigits(span.Slice(2, 2), 2, 2, out minute))
            {
                error = $"Horário básico inválido em '{span.ToString()}'.";
                return false;
            }
            if (span.Length > 4)
            {
                ReadOnlySpan<char> secSlice = span.Slice(4);
                int dotIdx = secSlice.IndexOfAny('.', ',');
                if ((dotIdx >= 0 && dotIdx != 2) || (dotIdx < 0 && secSlice.Length != 2) ||
                    !TryParseSecondsWithFraction(secSlice, out second, out microsecond))
                {
                    error = $"Segundos inválidos em horário básico '{span.ToString()}'.";
                    return false;
                }
            }
        }

        try
        {
            time = new SqlTime(hour, minute, second, microsecond);
            return true;
        }
        catch (StrataStorageException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private bool TrySplitTimeAndOffset(
        ReadOnlySpan<char> span,
        out ReadOnlySpan<char> timePart,
        out int? offsetMinutes,
        out string? error)
    {
        timePart = span;
        offsetMinutes = null;
        error = null;

        if (span.Length == 0)
        {
            error = "Parte horária do timestamp está vazia.";
            return false;
        }

        char last = span[span.Length - 1];
        if (last is 'Z' or 'z')
        {
            timePart = span.Slice(0, span.Length - 1);
            offsetMinutes = 0;
            return true;
        }

        int tzIdx = -1;
        for (int i = span.Length - 1; i >= 0; i--)
        {
            if (span[i] is '+' or '-')
            {
                tzIdx = i;
                break;
            }
        }

        if (tzIdx < 0)
        {
            return true;
        }

        timePart = span.Slice(0, tzIdx);
        ReadOnlySpan<char> offsetSpan = span.Slice(tzIdx);
        try
        {
            offsetMinutes = _utcConverter.ParseOffsetMinutes(offsetSpan.ToString());
            return true;
        }
        catch (StrataStorageException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryParseExactDigits(ReadOnlySpan<char> span, int minLen, int maxLen, out int value)
    {
        value = 0;
        if (span.Length < minLen || span.Length > maxLen)
        {
            return false;
        }
        int acc = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c < '0' || c > '9')
            {
                return false;
            }
            acc = (acc * 10) + (c - '0');
        }
        value = acc;
        return true;
    }

    private static int ParseAsciiInt(ReadOnlySpan<char> span)
    {
        int acc = 0;
        for (int i = 0; i < span.Length; i++)
        {
            acc = (acc * 10) + (span[i] - '0');
        }
        return acc;
    }

    private static bool TryParseUnsignedLong(ReadOnlySpan<char> span, out ulong value)
    {
        value = 0;
        if (span.Length == 0)
        {
            return false;
        }
        ulong acc = 0;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (c < '0' || c > '9')
            {
                return false;
            }
            uint digit = (uint)(c - '0');
            if (acc > (ulong.MaxValue - digit) / 10UL)
            {
                return false;
            }
            acc = (acc * 10UL) + digit;
        }
        value = acc;
        return true;
    }

    private static bool TryParseDecimalSeconds(ReadOnlySpan<char> span, out ulong wholeSeconds, out int microseconds)
    {
        wholeSeconds = 0;
        microseconds = 0;
        int dotIdx = span.IndexOfAny('.', ',');
        ReadOnlySpan<char> intPart = dotIdx >= 0 ? span.Slice(0, dotIdx) : span;
        if (!TryParseUnsignedLong(intPart, out wholeSeconds))
        {
            return false;
        }
        if (dotIdx < 0)
        {
            return true;
        }
        ReadOnlySpan<char> fracPart = span.Slice(dotIdx + 1);
        if (fracPart.Length == 0 || fracPart.Length > 9)
        {
            return false;
        }
        int scaled = 0;
        for (int i = 0; i < 6; i++)
        {
            int d = 0;
            if (i < fracPart.Length)
            {
                char c = fracPart[i];
                if (c < '0' || c > '9') return false;
                d = c - '0';
            }
            scaled = (scaled * 10) + d;
        }
        for (int i = 6; i < fracPart.Length; i++)
        {
            if (fracPart[i] < '0' || fracPart[i] > '9') return false;
        }
        microseconds = scaled;
        return true;
    }
}

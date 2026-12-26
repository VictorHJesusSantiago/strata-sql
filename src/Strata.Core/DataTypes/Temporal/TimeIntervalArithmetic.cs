using System;
using System.Globalization;
using System.Text;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Temporal;

/// <summary>
/// Intervalo temporal SQL de três componentes (Months, Days, Microseconds) preservando a semântica
/// distinta entre calendário variável (meses), dias civis (sujeitos a DST) e tempo decorrido exato.
/// </summary>
public readonly record struct SqlInterval(int Months, int Days, long Microseconds) : IComparable<SqlInterval>
{
    public static readonly SqlInterval Zero = new(0, 0, 0L);

    public Int128 NormalizedComparableMicroseconds =>
        ((Int128)Months * 30L * TimestampUtcConverter.MicrosecondsPerDay)
        + ((Int128)Days * TimestampUtcConverter.MicrosecondsPerDay)
        + Microseconds;

    public int CompareTo(SqlInterval other) =>
        NormalizedComparableMicroseconds.CompareTo(other.NormalizedComparableMicroseconds);

    public override string ToString() => TimeIntervalArithmetic.FormatSqlInterval(this);

    public static SqlInterval operator -(SqlInterval value) => TimeIntervalArithmetic.Negate(value);
    public static SqlInterval operator +(SqlInterval left, SqlInterval right) => TimeIntervalArithmetic.Add(left, right);
    public static SqlInterval operator -(SqlInterval left, SqlInterval right) => TimeIntervalArithmetic.Subtract(left, right);
    public static bool operator <(SqlInterval left, SqlInterval right) => left.CompareTo(right) < 0;
    public static bool operator <=(SqlInterval left, SqlInterval right) => left.CompareTo(right) <= 0;
    public static bool operator >(SqlInterval left, SqlInterval right) => left.CompareTo(right) > 0;
    public static bool operator >=(SqlInterval left, SqlInterval right) => left.CompareTo(right) >= 0;
}

/// <summary>
/// Motor de aritmética de intervalos temporais SQL: soma/subtração, escalonamento fracionário,
/// normalização (JustifyHours/Days/Interval), aplicação em datas e fusos com DST e parsing SQL.
/// </summary>
public sealed class TimeIntervalArithmetic
{
    public const int DaysPerMonthForJustify = 30;
    public const int MonthsPerYear = 12;

    private readonly DateCalendarEngine _calendar;
    private readonly TimestampUtcConverter _utcConverter;

    public TimeIntervalArithmetic()
        : this(new DateCalendarEngine(), new TimestampUtcConverter())
    {
    }

    public TimeIntervalArithmetic(DateCalendarEngine calendar, TimestampUtcConverter utcConverter)
    {
        _calendar = calendar ?? throw new ArgumentNullException(nameof(calendar));
        _utcConverter = utcConverter ?? throw new ArgumentNullException(nameof(utcConverter));
    }

    public static SqlInterval FromComponents(
        int years = 0,
        int months = 0,
        int days = 0,
        int hours = 0,
        int minutes = 0,
        int seconds = 0,
        long microseconds = 0)
    {
        Int128 totalMonths = ((Int128)years * MonthsPerYear) + months;
        if (totalMonths < int.MinValue || totalMonths > int.MaxValue)
        {
            throw new StrataStorageException("ST3120", "Overflow ao calcular total de meses do intervalo SQL.");
        }

        Int128 totalUs = ((Int128)hours * TimestampUtcConverter.MicrosecondsPerHour)
            + ((Int128)minutes * TimestampUtcConverter.MicrosecondsPerMinute)
            + ((Int128)seconds * TimestampUtcConverter.MicrosecondsPerSecond)
            + microseconds;
        if (totalUs < long.MinValue || totalUs > long.MaxValue)
        {
            throw new StrataStorageException("ST3120", "Overflow ao calcular microssegundos do intervalo SQL.");
        }

        return new SqlInterval((int)totalMonths, days, (long)totalUs);
    }

    public static SqlInterval Negate(SqlInterval value)
    {
        if (value.Months == int.MinValue || value.Days == int.MinValue || value.Microseconds == long.MinValue)
        {
            throw new StrataStorageException("ST3120", "Overflow ao negar componente mínimo de intervalo SQL.");
        }
        return new SqlInterval(-value.Months, -value.Days, -value.Microseconds);
    }

    public static SqlInterval Add(SqlInterval left, SqlInterval right)
    {
        Int128 months = (Int128)left.Months + right.Months;
        Int128 days = (Int128)left.Days + right.Days;
        Int128 us = (Int128)left.Microseconds + right.Microseconds;
        return CheckedCreate(months, days, us);
    }

    public static SqlInterval Subtract(SqlInterval left, SqlInterval right)
    {
        Int128 months = (Int128)left.Months - right.Months;
        Int128 days = (Int128)left.Days - right.Days;
        Int128 us = (Int128)left.Microseconds - right.Microseconds;
        return CheckedCreate(months, days, us);
    }

    public SqlInterval Multiply(SqlInterval interval, double factor)
    {
        if (double.IsNaN(factor) || double.IsInfinity(factor))
        {
            throw new StrataStorageException("ST3121", $"Fator multiplicador inválido para intervalo: '{factor}'.");
        }

        double rawMonths = interval.Months * factor;
        int wholeMonths = TruncateToInt(rawMonths);
        double monthRemainderDays = (rawMonths - wholeMonths) * DaysPerMonthForJustify;

        double rawDays = (interval.Days * factor) + monthRemainderDays;
        int wholeDays = TruncateToInt(rawDays);
        double dayRemainderUs = (rawDays - wholeDays) * TimestampUtcConverter.MicrosecondsPerDay;

        double rawUs = (interval.Microseconds * factor) + dayRemainderUs;
        if (double.IsNaN(rawUs) || double.IsInfinity(rawUs) || rawUs < long.MinValue || rawUs > long.MaxValue)
        {
            throw new StrataStorageException("ST3120", "Overflow ao multiplicar intervalo SQL.");
        }

        long finalUs = (long)Math.Round(rawUs, MidpointRounding.AwayFromZero);
        return new SqlInterval(wholeMonths, wholeDays, finalUs);
    }

    public SqlInterval Divide(SqlInterval interval, double divisor)
    {
        if (double.IsNaN(divisor) || double.IsInfinity(divisor) || divisor == 0.0)
        {
            throw new StrataStorageException("ST3121", $"Divisor inválido para intervalo SQL: '{divisor}'.");
        }

        double rawMonths = interval.Months / divisor;
        int wholeMonths = TruncateToInt(rawMonths);
        double monthRemainderDays = (rawMonths - wholeMonths) * DaysPerMonthForJustify;

        double rawDays = (interval.Days / divisor) + monthRemainderDays;
        int wholeDays = TruncateToInt(rawDays);
        double dayRemainderUs = (rawDays - wholeDays) * TimestampUtcConverter.MicrosecondsPerDay;

        double rawUs = (interval.Microseconds / divisor) + dayRemainderUs;
        if (double.IsNaN(rawUs) || double.IsInfinity(rawUs) || rawUs < long.MinValue || rawUs > long.MaxValue)
        {
            throw new StrataStorageException("ST3120", "Overflow ao dividir intervalo SQL.");
        }

        long finalUs = (long)Math.Round(rawUs, MidpointRounding.AwayFromZero);
        return new SqlInterval(wholeMonths, wholeDays, finalUs);
    }

    public SqlInterval JustifyHours(SqlInterval interval)
    {
        long carryDays = interval.Microseconds / TimestampUtcConverter.MicrosecondsPerDay;
        long remUs = interval.Microseconds % TimestampUtcConverter.MicrosecondsPerDay;
        return CheckedCreate(interval.Months, (Int128)interval.Days + carryDays, remUs);
    }

    public SqlInterval JustifyDays(SqlInterval interval)
    {
        int carryMonths = interval.Days / DaysPerMonthForJustify;
        int remDays = interval.Days % DaysPerMonthForJustify;
        return CheckedCreate((Int128)interval.Months + carryMonths, remDays, interval.Microseconds);
    }

    public SqlInterval JustifyInterval(SqlInterval interval)
    {
        SqlInterval step = JustifyDays(JustifyHours(interval));
        int months = step.Months;
        int days = step.Days;
        long us = step.Microseconds;

        if (months > 0 && (days < 0 || (days == 0 && us < 0)))
        {
            months--;
            days += DaysPerMonthForJustify;
        }
        else if (months < 0 && (days > 0 || (days == 0 && us > 0)))
        {
            months++;
            days -= DaysPerMonthForJustify;
        }

        if (days > 0 && us < 0)
        {
            days--;
            us += TimestampUtcConverter.MicrosecondsPerDay;
        }
        else if (days < 0 && us > 0)
        {
            days++;
            us -= TimestampUtcConverter.MicrosecondsPerDay;
        }

        return new SqlInterval(months, days, us);
    }

    public SqlDate AddToDate(SqlDate date, SqlInterval interval)
    {
        SqlDate afterMonths = interval.Months != 0 ? _calendar.AddMonths(date, interval.Months) : date;
        long timeWholeDays = TimestampUtcConverter.FloorDiv(interval.Microseconds, TimestampUtcConverter.MicrosecondsPerDay);
        long totalDays = (long)interval.Days + timeWholeDays;
        return _calendar.AddDays(afterMonths, totalDays);
    }

    public long AddToUtcTimestamp(long utcMicroseconds, SqlInterval interval)
    {
        TimestampUtcConverter.ValidateUtcRange(utcMicroseconds);
        long baseline = utcMicroseconds;
        if (interval.Months != 0)
        {
            SqlTimestamp parts = _utcConverter.FromEpochMicroseconds(baseline);
            SqlDate shiftedDate = _calendar.AddMonths(parts.Date, interval.Months);
            SqlTimestamp shifted = new(shiftedDate, parts.Hour, parts.Minute, parts.Second, parts.Microsecond);
            baseline = _utcConverter.ToEpochMicroseconds(shifted);
        }

        Int128 finalUtc = (Int128)baseline
            + ((Int128)interval.Days * TimestampUtcConverter.MicrosecondsPerDay)
            + interval.Microseconds;
        TimestampUtcConverter.ValidateUtcRange(finalUtc);
        return (long)finalUtc;
    }

    public ZonedConversionResult AddToZonedTimestamp(
        SqlTimestamp local,
        string zoneOrOffset,
        SqlInterval interval,
        DstAmbiguousPolicy ambiguousPolicy = DstAmbiguousPolicy.PreferEarlier,
        DstGapPolicy gapPolicy = DstGapPolicy.ShiftForward)
    {
        SqlDate shiftedDate = interval.Months != 0 ? _calendar.AddMonths(local.Date, interval.Months) : local.Date;
        if (interval.Days != 0)
        {
            shiftedDate = _calendar.AddDays(shiftedDate, interval.Days);
        }

        SqlTimestamp calendarShifted = new(shiftedDate, local.Hour, local.Minute, local.Second, local.Microsecond);
        ZonedConversionResult utcAfterCalendar = _utcConverter.ToUtc(calendarShifted, zoneOrOffset, ambiguousPolicy, gapPolicy);
        if (interval.Microseconds == 0)
        {
            return utcAfterCalendar;
        }

        Int128 finalUtc = (Int128)utcAfterCalendar.UtcMicroseconds + interval.Microseconds;
        TimestampUtcConverter.ValidateUtcRange(finalUtc);
        ZonedConversionResult result = _utcConverter.FromUtc((long)finalUtc, zoneOrOffset);
        return result with
        {
            WasAmbiguous = utcAfterCalendar.WasAmbiguous,
            WasGapAdjusted = utcAfterCalendar.WasGapAdjusted
        };
    }

    public SqlInterval Difference(long endUtcMicroseconds, long startUtcMicroseconds)
    {
        TimestampUtcConverter.ValidateUtcRange(endUtcMicroseconds);
        TimestampUtcConverter.ValidateUtcRange(startUtcMicroseconds);
        Int128 delta = (Int128)endUtcMicroseconds - startUtcMicroseconds;
        Int128 days = delta / TimestampUtcConverter.MicrosecondsPerDay;
        long remUs = (long)(delta % TimestampUtcConverter.MicrosecondsPerDay);
        return CheckedCreate(0, days, remUs);
    }

    public bool TryParseSqlInterval(string input, out SqlInterval result, out string? error)
    {
        result = SqlInterval.Zero;
        error = null;
        if (string.IsNullOrWhiteSpace(input))
        {
            error = "Literal de intervalo não pode ser vazio.";
            return false;
        }

        string trimmed = input.Trim();
        if (trimmed.StartsWith("P", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("-P", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("+P", StringComparison.OrdinalIgnoreCase))
        {
            return Iso8601Parser.TryParseDurationCore(trimmed, out result, out error);
        }

        string[] tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Int128 months = 0;
        Int128 days = 0;
        Int128 us = 0;
        int i = 0;
        bool parsedAny = false;

        while (i < tokens.Length)
        {
            string tok = tokens[i];
            if (tok.Contains(':', StringComparison.Ordinal))
            {
                if (!TryParseTimeFragment(tok, out long fragUs, out error))
                {
                    return false;
                }
                us += fragUs;
                parsedAny = true;
                i++;
                continue;
            }

            if (i + 1 >= tokens.Length)
            {
                error = $"Token de intervalo incompleto sem unidade em '{tok}'.";
                return false;
            }
            if (!long.TryParse(tok, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long qty))
            {
                error = $"Quantidade numérica inválida no intervalo: '{tok}'.";
                return false;
            }

            string unit = tokens[i + 1].ToLowerInvariant();
            switch (unit)
            {
                case "y":
                case "yr":
                case "yrs":
                case "year":
                case "years":
                    months += (Int128)qty * MonthsPerYear;
                    break;
                case "mon":
                case "mons":
                case "month":
                case "months":
                    months += qty;
                    break;
                case "w":
                case "wk":
                case "wks":
                case "week":
                case "weeks":
                    days += (Int128)qty * 7L;
                    break;
                case "d":
                case "day":
                case "days":
                    days += qty;
                    break;
                case "h":
                case "hr":
                case "hrs":
                case "hour":
                case "hours":
                    us += (Int128)qty * TimestampUtcConverter.MicrosecondsPerHour;
                    break;
                case "m":
                case "min":
                case "mins":
                case "minute":
                case "minutes":
                    us += (Int128)qty * TimestampUtcConverter.MicrosecondsPerMinute;
                    break;
                case "s":
                case "sec":
                case "secs":
                case "second":
                case "seconds":
                    us += (Int128)qty * TimestampUtcConverter.MicrosecondsPerSecond;
                    break;
                case "ms":
                case "millisecond":
                case "milliseconds":
                    us += (Int128)qty * 1_000L;
                    break;
                case "us":
                case "microsecond":
                case "microseconds":
                    us += qty;
                    break;
                default:
                    error = $"Unidade de intervalo SQL desconhecida: '{tokens[i + 1]}'.";
                    return false;
            }
            parsedAny = true;
            i += 2;
        }

        if (!parsedAny)
        {
            error = "Nenhum componente de intervalo válido encontrado.";
            return false;
        }

        if (months < int.MinValue || months > int.MaxValue ||
            days < int.MinValue || days > int.MaxValue ||
            us < long.MinValue || us > long.MaxValue)
        {
            error = "Overflow nos componentes do intervalo SQL.";
            return false;
        }

        result = new SqlInterval((int)months, (int)days, (long)us);
        return true;
    }

    public SqlInterval ParseSqlInterval(string input)
    {
        if (!TryParseSqlInterval(input, out SqlInterval result, out string? error))
        {
            throw new StrataStorageException("ST3122", error ?? "Erro ao analisar intervalo SQL.");
        }
        return result;
    }

    public static string FormatSqlInterval(SqlInterval interval)
    {
        if (interval == SqlInterval.Zero)
        {
            return "00:00:00";
        }
        StringBuilder sb = new();
        int years = interval.Months / MonthsPerYear;
        int remMonths = interval.Months % MonthsPerYear;
        if (years != 0)
        {
            sb.Append(years).Append(Math.Abs(years) == 1 ? " year" : " years");
        }
        if (remMonths != 0)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(remMonths).Append(Math.Abs(remMonths) == 1 ? " mon" : " mons");
        }
        if (interval.Days != 0)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(interval.Days).Append(Math.Abs(interval.Days) == 1 ? " day" : " days");
        }
        if (interval.Microseconds != 0 || sb.Length == 0)
        {
            if (sb.Length > 0) sb.Append(' ');
            long us = interval.Microseconds;
            if (us < 0)
            {
                sb.Append('-');
                us = -us;
            }
            long hours = us / TimestampUtcConverter.MicrosecondsPerHour;
            long remH = us % TimestampUtcConverter.MicrosecondsPerHour;
            long minutes = remH / TimestampUtcConverter.MicrosecondsPerMinute;
            long remM = remH % TimestampUtcConverter.MicrosecondsPerMinute;
            long seconds = remM / TimestampUtcConverter.MicrosecondsPerSecond;
            long frac = remM % TimestampUtcConverter.MicrosecondsPerSecond;
            sb.Append($"{hours:D2}:{minutes:D2}:{seconds:D2}");
            if (frac != 0)
            {
                sb.Append($".{frac:D6}");
            }
        }
        return sb.ToString();
    }

    private static bool TryParseTimeFragment(string token, out long microseconds, out string? error)
    {
        microseconds = 0;
        error = null;
        int sign = 1;
        string body = token;
        if (body[0] == '-' || body[0] == '+')
        {
            sign = body[0] == '-' ? -1 : 1;
            body = body.Substring(1);
        }
        string[] parts = body.Split(':');
        if (parts.Length is < 2 or > 3)
        {
            error = $"Fragmento horário inválido no intervalo: '{token}'.";
            return false;
        }
        if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long hours) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            minutes > 59)
        {
            error = $"Horas ou minutos inválidos no fragmento '{token}'.";
            return false;
        }
        int seconds = 0;
        int fracUs = 0;
        if (parts.Length == 3)
        {
            if (!Iso8601Parser.TryParseSecondsWithFraction(parts[2].AsSpan(), out seconds, out fracUs) || seconds > 59)
            {
                error = $"Segundos inválidos no fragmento '{token}'.";
                return false;
            }
        }
        Int128 total = ((Int128)hours * TimestampUtcConverter.MicrosecondsPerHour)
            + ((Int128)minutes * TimestampUtcConverter.MicrosecondsPerMinute)
            + ((Int128)seconds * TimestampUtcConverter.MicrosecondsPerSecond)
            + fracUs;
        total *= sign;
        if (total < long.MinValue || total > long.MaxValue)
        {
            error = $"Overflow no fragmento horário '{token}'.";
            return false;
        }
        microseconds = (long)total;
        return true;
    }

    private static SqlInterval CheckedCreate(Int128 months, Int128 days, Int128 microseconds)
    {
        if (months < int.MinValue || months > int.MaxValue ||
            days < int.MinValue || days > int.MaxValue ||
            microseconds < long.MinValue || microseconds > long.MaxValue)
        {
            throw new StrataStorageException("ST3120", "Overflow aritmético em operação com intervalo SQL.");
        }
        return new SqlInterval((int)months, (int)days, (long)microseconds);
    }

    private static int TruncateToInt(double value)
    {
        double truncated = Math.Truncate(value);
        if (double.IsNaN(truncated) || double.IsInfinity(truncated) || truncated < int.MinValue || truncated > int.MaxValue)
        {
            throw new StrataStorageException("ST3120", $"Overflow ao converter valor '{value}' para inteiro de intervalo.");
        }
        return (int)truncated;
    }
}

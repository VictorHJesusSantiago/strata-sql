using System;
using System.Collections.Generic;
using Strata.Core.Storage;

namespace Strata.Core.DataTypes.Temporal;

/// <summary>
/// Data calendárica SQL no calendário gregoriano proléptico (0001-01-01 a 9999-12-31).
/// </summary>
public readonly record struct SqlDate : IComparable<SqlDate>
{
    public static readonly SqlDate MinValue = new(1, 1, 1);
    public static readonly SqlDate MaxValue = new(9999, 12, 31);
    public static readonly SqlDate UnixEpoch = new(1970, 1, 1);

    public int Year { get; }
    public int Month { get; }
    public int Day { get; }

    public SqlDate(int year, int month, int day)
    {
        DateCalendarEngine.ValidateDate(year, month, day);
        Year = year;
        Month = month;
        Day = day;
    }

    public int CompareTo(SqlDate other)
    {
        int cmp = Year.CompareTo(other.Year);
        if (cmp != 0)
        {
            return cmp;
        }
        cmp = Month.CompareTo(other.Month);
        return cmp != 0 ? cmp : Day.CompareTo(other.Day);
    }

    public string ToIsoString() => $"{Year:D4}-{Month:D2}-{Day:D2}";
    public override string ToString() => ToIsoString();

    public static bool operator <(SqlDate left, SqlDate right) => left.CompareTo(right) < 0;
    public static bool operator <=(SqlDate left, SqlDate right) => left.CompareTo(right) <= 0;
    public static bool operator >(SqlDate left, SqlDate right) => left.CompareTo(right) > 0;
    public static bool operator >=(SqlDate left, SqlDate right) => left.CompareTo(right) >= 0;
}

public readonly record struct IsoWeekDate(int IsoYear, int IsoWeek, int IsoDayOfWeek);

public readonly record struct CalendarAge(int Years, int Months, int Days, bool IsNegative);

/// <summary>
/// Motor de calendário gregoriano proléptico em aritmética O(1) para conversão epoch/JDN,
/// semanas ISO-8601, aritmética de meses/anos com clamping e cálculo de dias úteis.
/// </summary>
public sealed class DateCalendarEngine
{
    public const int MinYear = 1;
    public const int MaxYear = 9999;
    public const long MinUnixDays = -719162L;
    public const long MaxUnixDays = 2932896L;
    public const long JulianUnixEpochOffset = 2440588L;

    private static readonly int[] CommonDaysInMonth = { 0, 31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31 };
    private static readonly int[] CommonCumulativeDays = { 0, 0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334 };

    public static bool IsLeapYear(int year)
    {
        if (year < MinYear || year > MaxYear)
        {
            throw new StrataStorageException("ST3101", $"Ano '{year}' fora do intervalo SQL válido [{MinYear}, {MaxYear}].");
        }
        return (year % 4 == 0 && year % 100 != 0) || (year % 400 == 0);
    }

    public static int GetDaysInMonth(int year, int month)
    {
        if (month < 1 || month > 12)
        {
            throw new StrataStorageException("ST3102", $"Mês '{month}' inválido; esperado entre 1 e 12.");
        }
        bool leap = IsLeapYear(year);
        return month == 2 && leap ? 29 : CommonDaysInMonth[month];
    }

    public static int GetDaysInYear(int year) => IsLeapYear(year) ? 366 : 365;

    public static void ValidateDate(int year, int month, int day)
    {
        int maxDay = GetDaysInMonth(year, month);
        if (day < 1 || day > maxDay)
        {
            throw new StrataStorageException(
                "ST3103",
                $"Dia '{day}' inválido para {year:D4}-{month:D2} (máximo {maxDay}).");
        }
    }

    public static SqlDate CreateDate(int year, int month, int day) => new(year, month, day);

    public static long DaysFromCivil(int year, int month, int day)
    {
        ValidateDate(year, month, day);
        long y = year - (month <= 2 ? 1L : 0L);
        long era = (y >= 0 ? y : y - 399) / 400;
        long yoe = y - era * 400;
        long doy = (153 * (month + (month > 2 ? -3 : 9)) + 2) / 5 + day - 1;
        long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097 + doe - 719468;
    }

    public static long ToUnixDays(SqlDate date) => DaysFromCivil(date.Year, date.Month, date.Day);

    public static SqlDate CivilFromDays(long daysSinceUnixEpoch)
    {
        if (daysSinceUnixEpoch < MinUnixDays || daysSinceUnixEpoch > MaxUnixDays)
        {
            throw new StrataStorageException(
                "ST3104",
                $"Contagem de dias '{daysSinceUnixEpoch}' fora dos limites SQL [{MinUnixDays}, {MaxUnixDays}].");
        }
        long zAdj = daysSinceUnixEpoch + 719468;
        long era = (zAdj >= 0 ? zAdj : zAdj - 146096) / 146097;
        long doe = zAdj - era * 146097;
        long yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        long y = yoe + era * 400;
        long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        long mp = (5 * doy + 2) / 153;
        int d = (int)(doy - (153 * mp + 2) / 5 + 1);
        int m = (int)(mp + (mp < 10 ? 3 : -9));
        int year = (int)(y + (m <= 2 ? 1 : 0));
        return new SqlDate(year, m, d);
    }

    public static long ToJulianDayNumber(SqlDate date) => ToUnixDays(date) + JulianUnixEpochOffset;

    public static SqlDate FromJulianDayNumber(long jdn) => CivilFromDays(jdn - JulianUnixEpochOffset);

    public int GetDayOfYear(SqlDate date)
    {
        ValidateDate(date.Year, date.Month, date.Day);
        int baseDoy = CommonCumulativeDays[date.Month] + date.Day;
        if (date.Month > 2 && IsLeapYear(date.Year))
        {
            baseDoy++;
        }
        return baseDoy;
    }

    public int GetQuarter(SqlDate date)
    {
        ValidateDate(date.Year, date.Month, date.Day);
        return ((date.Month - 1) / 3) + 1;
    }

    public DayOfWeek GetDayOfWeek(SqlDate date)
    {
        long days = ToUnixDays(date);
        int index = (int)(((days + 4) % 7 + 7) % 7);
        return (DayOfWeek)index;
    }

    public int GetIsoDayOfWeek(SqlDate date)
    {
        long days = ToUnixDays(date);
        return (int)(((days + 3) % 7 + 7) % 7) + 1;
    }

    public IsoWeekDate GetIsoWeek(SqlDate date)
    {
        int isoDow = GetIsoDayOfWeek(date);
        long days = ToUnixDays(date);
        long thursdayDays = days + (4 - isoDow);
        if (thursdayDays < MinUnixDays || thursdayDays > MaxUnixDays)
        {
            throw new StrataStorageException(
                "ST3105",
                $"Semana ISO de '{date}' excede o limite do calendário SQL.");
        }
        SqlDate thursday = CivilFromDays(thursdayDays);
        long jan1Days = DaysFromCivil(thursday.Year, 1, 1);
        int week = (int)((thursdayDays - jan1Days) / 7) + 1;
        return new IsoWeekDate(thursday.Year, week, isoDow);
    }

    public SqlDate FromIsoWeek(int isoYear, int isoWeek, int isoDayOfWeek)
    {
        if (isoYear < MinYear || isoYear > MaxYear)
        {
            throw new StrataStorageException("ST3101", $"Ano ISO '{isoYear}' fora do intervalo [{MinYear}, {MaxYear}].");
        }
        if (isoWeek < 1 || isoWeek > 53)
        {
            throw new StrataStorageException("ST3105", $"Semana ISO '{isoWeek}' inválida; esperado entre 1 e 53.");
        }
        if (isoDayOfWeek < 1 || isoDayOfWeek > 7)
        {
            throw new StrataStorageException("ST3105", $"Dia da semana ISO '{isoDayOfWeek}' inválido; esperado entre 1 e 7.");
        }

        SqlDate jan4 = new(isoYear, 1, 4);
        long jan4Days = ToUnixDays(jan4);
        int jan4Dow = GetIsoDayOfWeek(jan4);
        long week1MondayDays = jan4Days - (jan4Dow - 1);
        long targetDays = week1MondayDays + ((isoWeek - 1L) * 7L) + (isoDayOfWeek - 1L);
        SqlDate candidate = CivilFromDays(targetDays);
        IsoWeekDate verified = GetIsoWeek(candidate);
        if (verified.IsoYear != isoYear || verified.IsoWeek != isoWeek || verified.IsoDayOfWeek != isoDayOfWeek)
        {
            throw new StrataStorageException(
                "ST3105",
                $"Data ISO '{isoYear:D4}-W{isoWeek:D2}-{isoDayOfWeek}' não existe neste ano.");
        }
        return candidate;
    }

    public SqlDate AddDays(SqlDate date, long days)
    {
        long current = ToUnixDays(date);
        Int128 target = (Int128)current + days;
        if (target < MinUnixDays || target > MaxUnixDays)
        {
            throw new StrataStorageException(
                "ST3104",
                $"Adição de {days} dias a '{date}' ultrapassa os limites do calendário SQL.");
        }
        return CivilFromDays((long)target);
    }

    public SqlDate AddMonths(SqlDate date, int months)
    {
        ValidateDate(date.Year, date.Month, date.Day);
        long totalMonths = ((long)date.Year * 12L) + (date.Month - 1L) + months;
        if (totalMonths < 12L * MinYear || totalMonths > (12L * MaxYear) + 11L)
        {
            throw new StrataStorageException(
                "ST3104",
                $"Adição de {months} meses a '{date}' ultrapassa os limites do calendário SQL.");
        }
        int newYear = (int)(totalMonths / 12L);
        int newMonth = (int)(totalMonths % 12L) + 1;
        int clampedDay = Math.Min(date.Day, GetDaysInMonth(newYear, newMonth));
        return new SqlDate(newYear, newMonth, clampedDay);
    }

    public SqlDate AddYears(SqlDate date, int years)
    {
        long candidate = (long)years * 12L;
        if (candidate < int.MinValue || candidate > int.MaxValue)
        {
            throw new StrataStorageException("ST3104", $"Deslocamento de anos '{years}' excede o limite suportado.");
        }
        return AddMonths(date, (int)candidate);
    }

    public SqlDate EndOfMonth(SqlDate date) => new(date.Year, date.Month, GetDaysInMonth(date.Year, date.Month));

    public SqlDate StartOfQuarter(SqlDate date)
    {
        int firstMonth = ((GetQuarter(date) - 1) * 3) + 1;
        return new SqlDate(date.Year, firstMonth, 1);
    }

    public SqlDate EndOfQuarter(SqlDate date)
    {
        int lastMonth = GetQuarter(date) * 3;
        return new SqlDate(date.Year, lastMonth, GetDaysInMonth(date.Year, lastMonth));
    }

    public SqlDate NextWeekday(SqlDate date, DayOfWeek target, bool includeCurrent = false)
    {
        int currentDow = (int)GetDayOfWeek(date);
        int delta = (((int)target - currentDow) + 7) % 7;
        if (delta == 0 && !includeCurrent)
        {
            delta = 7;
        }
        return AddDays(date, delta);
    }

    public SqlDate PreviousWeekday(SqlDate date, DayOfWeek target, bool includeCurrent = false)
    {
        int currentDow = (int)GetDayOfWeek(date);
        int delta = ((currentDow - (int)target) + 7) % 7;
        if (delta == 0 && !includeCurrent)
        {
            delta = 7;
        }
        return AddDays(date, -delta);
    }

    public bool IsWeekend(SqlDate date)
    {
        DayOfWeek dow = GetDayOfWeek(date);
        return dow == DayOfWeek.Saturday || dow == DayOfWeek.Sunday;
    }

    public SqlDate AddBusinessDays(SqlDate date, int businessDays, IReadOnlySet<SqlDate>? holidays = null)
    {
        if (businessDays == 0)
        {
            return date;
        }
        int step = businessDays > 0 ? 1 : -1;
        int remaining = Math.Abs(businessDays);
        SqlDate cursor = date;
        while (remaining > 0)
        {
            cursor = AddDays(cursor, step);
            if (!IsWeekend(cursor) && (holidays is null || !holidays.Contains(cursor)))
            {
                remaining--;
            }
        }
        return cursor;
    }

    public int CountBusinessDays(SqlDate startInclusive, SqlDate endInclusive, IReadOnlySet<SqlDate>? holidays = null)
    {
        if (startInclusive > endInclusive)
        {
            return -CountBusinessDays(endInclusive, startInclusive, holidays);
        }
        long startDays = ToUnixDays(startInclusive);
        long endDays = ToUnixDays(endInclusive);
        long totalSpan = endDays - startDays + 1;
        long fullWeeks = totalSpan / 7;
        long count = fullWeeks * 5;
        long tail = totalSpan % 7;
        for (long i = 0; i < tail; i++)
        {
            SqlDate d = CivilFromDays(startDays + (fullWeeks * 7) + i);
            if (!IsWeekend(d))
            {
                count++;
            }
        }
        if (holidays is not null && holidays.Count > 0)
        {
            foreach (SqlDate holiday in holidays)
            {
                if (holiday >= startInclusive && holiday <= endInclusive && !IsWeekend(holiday))
                {
                    count--;
                }
            }
        }
        return checked((int)count);
    }

    public long DaysBetween(SqlDate start, SqlDate end) => ToUnixDays(end) - ToUnixDays(start);

    public CalendarAge ComputeCalendarAge(SqlDate start, SqlDate end)
    {
        bool negative = false;
        SqlDate from = start;
        SqlDate to = end;
        if (from > to)
        {
            negative = true;
            from = end;
            to = start;
        }

        int totalMonths = ((to.Year - from.Year) * 12) + (to.Month - from.Month);
        if (to.Day < from.Day && totalMonths > 0)
        {
            totalMonths--;
        }
        SqlDate anchor = AddMonths(from, totalMonths);
        int days = (int)DaysBetween(anchor, to);
        int years = totalMonths / 12;
        int months = totalMonths % 12;
        return new CalendarAge(years, months, days, negative);
    }
}

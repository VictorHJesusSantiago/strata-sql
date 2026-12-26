using System;
using System.Collections.Generic;
using Strata.Core.DataTypes.Temporal;
using Strata.Core.Storage;
using Xunit;

namespace Strata.Core.Tests.DataTypes.Temporal;

public sealed class TemporalTypesTests
{
    [Fact]
    public void DateCalendarEngine_LeapYearsEpochJdnAndValidation_ShouldBeExact()
    {
        Assert.False(DateCalendarEngine.IsLeapYear(1900));
        Assert.True(DateCalendarEngine.IsLeapYear(2000));
        Assert.True(DateCalendarEngine.IsLeapYear(2024));
        Assert.False(DateCalendarEngine.IsLeapYear(2100));

        Assert.Equal("ST3101", Assert.Throws<StrataStorageException>(() => DateCalendarEngine.IsLeapYear(0)).Code);
        Assert.Equal("ST3101", Assert.Throws<StrataStorageException>(() => DateCalendarEngine.IsLeapYear(10000)).Code);
        Assert.Equal("ST3102", Assert.Throws<StrataStorageException>(() => DateCalendarEngine.GetDaysInMonth(2024, 13)).Code);
        Assert.Equal("ST3103", Assert.Throws<StrataStorageException>(() => new SqlDate(2025, 2, 29)).Code);
        Assert.Equal("ST3103", Assert.Throws<StrataStorageException>(() => new SqlDate(2024, 4, 31)).Code);

        Assert.Equal(0L, DateCalendarEngine.ToUnixDays(SqlDate.UnixEpoch));
        Assert.Equal(DateCalendarEngine.MinUnixDays, DateCalendarEngine.ToUnixDays(SqlDate.MinValue));
        Assert.Equal(DateCalendarEngine.MaxUnixDays, DateCalendarEngine.ToUnixDays(SqlDate.MaxValue));
        Assert.Equal(11016L, DateCalendarEngine.DaysFromCivil(2000, 2, 29));
        Assert.Equal(new SqlDate(2000, 2, 29), DateCalendarEngine.CivilFromDays(11016L));
        Assert.Equal(new SqlDate(1969, 12, 31), DateCalendarEngine.CivilFromDays(-1L));

        Assert.Equal(2440588L, DateCalendarEngine.ToJulianDayNumber(SqlDate.UnixEpoch));
        Assert.Equal(2451545L, DateCalendarEngine.ToJulianDayNumber(new SqlDate(2000, 1, 1)));
        Assert.Equal(new SqlDate(2000, 1, 1), DateCalendarEngine.FromJulianDayNumber(2451545L));

        Assert.Equal("ST3104", Assert.Throws<StrataStorageException>(() => DateCalendarEngine.CivilFromDays(DateCalendarEngine.MaxUnixDays + 1)).Code);
        Assert.Equal("ST3104", Assert.Throws<StrataStorageException>(() => DateCalendarEngine.CivilFromDays(DateCalendarEngine.MinUnixDays - 1)).Code);
    }

    [Fact]
    public void DateCalendarEngine_IsoWeeksBusinessDaysAndAge_ShouldHandleBoundaries()
    {
        DateCalendarEngine cal = new();

        IsoWeekDate jan1_2021 = cal.GetIsoWeek(new SqlDate(2021, 1, 1));
        Assert.Equal(new IsoWeekDate(2020, 53, 5), jan1_2021);
        Assert.Equal(new SqlDate(2021, 1, 1), cal.FromIsoWeek(2020, 53, 5));

        IsoWeekDate dec30_2019 = cal.GetIsoWeek(new SqlDate(2019, 12, 30));
        Assert.Equal(new IsoWeekDate(2020, 1, 1), dec30_2019);
        Assert.Equal("ST3105", Assert.Throws<StrataStorageException>(() => cal.FromIsoWeek(2025, 53, 1)).Code);

        Assert.Equal(new SqlDate(2024, 2, 29), cal.AddMonths(new SqlDate(2024, 1, 31), 1));
        Assert.Equal(new SqlDate(2025, 2, 28), cal.AddMonths(new SqlDate(2025, 1, 31), 1));
        Assert.Equal(new SqlDate(2025, 2, 28), cal.AddYears(new SqlDate(2024, 2, 29), 1));
        Assert.Equal(new SqlDate(2024, 2, 29), cal.EndOfMonth(new SqlDate(2024, 2, 5)));
        Assert.Equal(new SqlDate(2026, 4, 1), cal.StartOfQuarter(new SqlDate(2026, 5, 19)));
        Assert.Equal(new SqlDate(2026, 6, 30), cal.EndOfQuarter(new SqlDate(2026, 5, 19)));

        SqlDate monday = new(2026, 12, 21);
        Assert.Equal(DayOfWeek.Monday, cal.GetDayOfWeek(monday));
        Assert.Equal(new SqlDate(2026, 12, 28), cal.NextWeekday(monday, DayOfWeek.Monday, includeCurrent: false));
        Assert.Equal(monday, cal.NextWeekday(monday, DayOfWeek.Monday, includeCurrent: true));
        Assert.Equal(new SqlDate(2026, 12, 18), cal.PreviousWeekday(monday, DayOfWeek.Friday));

        HashSet<SqlDate> holidays = new() { new SqlDate(2026, 12, 25) };
        SqlDate bizEnd = cal.AddBusinessDays(new SqlDate(2026, 12, 23), 3, holidays);
        Assert.Equal(new SqlDate(2026, 12, 29), bizEnd);
        Assert.Equal(new SqlDate(2026, 12, 23), cal.AddBusinessDays(bizEnd, -3, holidays));
        Assert.Equal(4, cal.CountBusinessDays(new SqlDate(2026, 12, 23), new SqlDate(2026, 12, 29), holidays));

        SqlDate birth = new(2024, 1, 31);
        SqlDate asOf = new(2024, 3, 1);
        CalendarAge age = cal.ComputeCalendarAge(birth, asOf);
        Assert.Equal(new CalendarAge(0, 1, 1, false), age);
        Assert.Equal(asOf, cal.AddDays(cal.AddMonths(birth, (age.Years * 12) + age.Months), age.Days));
        Assert.True(cal.ComputeCalendarAge(asOf, birth).IsNegative);
    }

    [Fact]
    public void TimestampUtcConverter_EpochOffsetsAndDstTransitions_ShouldConvertAccurately()
    {
        TimestampUtcConverter utc = new();

        SqlTimestamp preEpoch = utc.FromEpochMicroseconds(-1L);
        Assert.Equal(new SqlTimestamp(1969, 12, 31, 23, 59, 59, 999_999), preEpoch);
        Assert.Equal(-1L, utc.ToEpochMicroseconds(preEpoch));
        Assert.Equal(TimestampUtcConverter.MinUtcMicroseconds, utc.ToEpochMicroseconds(SqlTimestamp.MinValue));
        Assert.Equal(TimestampUtcConverter.MaxUtcMicroseconds, utc.ToEpochMicroseconds(SqlTimestamp.MaxValue));

        Assert.Equal(0, utc.ParseOffsetMinutes("Z"));
        Assert.Equal(180, utc.ParseOffsetMinutes("+03:00"));
        Assert.Equal(-330, utc.ParseOffsetMinutes("-0530"));
        Assert.Equal(-240, utc.ParseOffsetMinutes("UTC-04"));
        Assert.Equal("ST3114", Assert.Throws<StrataStorageException>(() => utc.ParseOffsetMinutes("+15:00")).Code);
        Assert.False(utc.TryResolveZone("+99:00", out _, out _));
        Assert.False(utc.TryResolveZone("Mars/Olympus", out _, out _));

        SqlTimestamp gapLocal = new(2024, 3, 10, 2, 30, 0, 250_000);
        Assert.Equal("ST3112", Assert.Throws<StrataStorageException>(() =>
            utc.ToUtc(gapLocal, "America/New_York", DstAmbiguousPolicy.PreferEarlier, DstGapPolicy.ThrowError)).Code);

        ZonedConversionResult shifted = utc.ToUtc(gapLocal, "America/New_York", DstAmbiguousPolicy.PreferEarlier, DstGapPolicy.ShiftForward);
        Assert.True(shifted.WasGapAdjusted);
        Assert.True(shifted.IsDaylightSavingTime);
        Assert.Equal(-240, shifted.OffsetMinutes);
        Assert.Equal(new SqlTimestamp(2024, 3, 10, 3, 30, 0, 250_000), shifted.LocalTimestamp);
        Assert.Equal(utc.ToEpochMicroseconds(new SqlTimestamp(2024, 3, 10, 7, 30, 0, 250_000)), shifted.UtcMicroseconds);

        ZonedConversionResult clamped = utc.ToUtc(gapLocal, "America/New_York", DstAmbiguousPolicy.PreferEarlier, DstGapPolicy.ClampToTransition);
        Assert.Equal(new SqlTimestamp(2024, 3, 10, 3, 0, 0, 0), clamped.LocalTimestamp);
        Assert.Equal(utc.ToEpochMicroseconds(new SqlTimestamp(2024, 3, 10, 7, 0, 0, 0)), clamped.UtcMicroseconds);

        SqlTimestamp fallBackLocal = new(2024, 11, 3, 1, 30, 0, 0);
        Assert.Equal("ST3113", Assert.Throws<StrataStorageException>(() =>
            utc.ToUtc(fallBackLocal, "America/New_York", DstAmbiguousPolicy.ThrowError)).Code);

        ZonedConversionResult earlier = utc.ToUtc(fallBackLocal, "America/New_York", DstAmbiguousPolicy.PreferEarlier);
        ZonedConversionResult later = utc.ToUtc(fallBackLocal, "America/New_York", DstAmbiguousPolicy.PreferLater);
        Assert.True(earlier.WasAmbiguous);
        Assert.True(earlier.IsDaylightSavingTime);
        Assert.False(later.IsDaylightSavingTime);
        Assert.Equal(TimestampUtcConverter.MicrosecondsPerHour, later.UtcMicroseconds - earlier.UtcMicroseconds);

        ZonedConversionResult tokyo = utc.ConvertBetweenZones(new SqlTimestamp(2026, 6, 15, 10, 0, 0), "UTC", "Asia/Tokyo");
        Assert.Equal(new SqlTimestamp(2026, 6, 15, 19, 0, 0), tokyo.LocalTimestamp);
        Assert.Equal(540, tokyo.OffsetMinutes);
    }

    [Fact]
    public void TimeIntervalArithmetic_OperationsJustifyDstAndParsing_ShouldWorkCorrectly()
    {
        TimeIntervalArithmetic arith = new();
        TimestampUtcConverter utc = new();

        SqlInterval oneMonth = TimeIntervalArithmetic.FromComponents(months: 1);
        SqlInterval scaled = arith.Multiply(oneMonth, 1.5);
        Assert.Equal(new SqlInterval(1, 15, 0), scaled);
        Assert.Equal(new SqlInterval(0, 0, 12 * TimestampUtcConverter.MicrosecondsPerHour), arith.Divide(new SqlInterval(0, 1, 0), 2.0));

        Assert.Equal("ST3121", Assert.Throws<StrataStorageException>(() => arith.Divide(oneMonth, 0.0)).Code);
        Assert.Equal("ST3120", Assert.Throws<StrataStorageException>(() => TimeIntervalArithmetic.Negate(new SqlInterval(int.MinValue, 0, 0))).Code);

        SqlInterval mixed = TimeIntervalArithmetic.FromComponents(months: 1, hours: -1);
        SqlInterval justified = arith.JustifyInterval(mixed);
        Assert.Equal(new SqlInterval(0, 29, 23 * TimestampUtcConverter.MicrosecondsPerHour), justified);

        Assert.Equal(new SqlDate(2024, 3, 1), arith.AddToDate(new SqlDate(2024, 1, 31), new SqlInterval(1, 1, 0)));
        Assert.Equal(new SqlDate(2026, 1, 9), arith.AddToDate(new SqlDate(2026, 1, 10), new SqlInterval(0, 0, -1_000_000)));

        SqlTimestamp beforeSpring = new(2024, 3, 9, 9, 0, 0);
        ZonedConversionResult plusOneDay = arith.AddToZonedTimestamp(beforeSpring, "America/New_York", new SqlInterval(0, 1, 0));
        ZonedConversionResult plus24Hours = arith.AddToZonedTimestamp(beforeSpring, "America/New_York", TimeIntervalArithmetic.FromComponents(hours: 24));
        Assert.Equal(new SqlTimestamp(2024, 3, 10, 9, 0, 0), plusOneDay.LocalTimestamp);
        Assert.Equal(new SqlTimestamp(2024, 3, 10, 10, 0, 0), plus24Hours.LocalTimestamp);
        Assert.Equal(23 * TimestampUtcConverter.MicrosecondsPerHour, plusOneDay.UtcMicroseconds - utc.ToUtc(beforeSpring, "America/New_York").UtcMicroseconds);

        SqlInterval parsed = arith.ParseSqlInterval("1 year 2 mons 3 days 04:05:06.125");
        Assert.Equal(14, parsed.Months);
        Assert.Equal(3, parsed.Days);
        Assert.Equal(((4L * 3600 + 5 * 60 + 6) * 1_000_000L) + 125_000L, parsed.Microseconds);
        Assert.Equal("1 year 2 mons 3 days 04:05:06.125000", TimeIntervalArithmetic.FormatSqlInterval(parsed));
        Assert.Equal("ST3122", Assert.Throws<StrataStorageException>(() => arith.ParseSqlInterval("5 fortnights")).Code);
    }

    [Fact]
    public void Iso8601Parser_DatesTimesTimestampsAndDurations_ShouldValidateStrictly()
    {
        Iso8601Parser parser = new();

        Assert.Equal(new SqlDate(2026, 2, 28), parser.ParseDate("2026-02-28"));
        Assert.Equal(new SqlDate(2026, 2, 28), parser.ParseDate("20260228"));
        Assert.Equal(new SqlDate(2021, 1, 1), parser.ParseDate("2020-W53-5"));
        Assert.Equal(new SqlDate(2021, 1, 1), parser.ParseDate("2020W535"));
        Assert.Equal(new SqlDate(2024, 12, 31), parser.ParseDate("2024-366"));
        Assert.Equal("ST3131", Assert.Throws<StrataStorageException>(() => parser.ParseDate("2025-366")).Code);
        Assert.Equal("ST3131", Assert.Throws<StrataStorageException>(() => parser.ParseDate("2025-W53-1")).Code);

        SqlTime t = parser.ParseTime("23:59:58,123456789");
        Assert.Equal(new SqlTime(23, 59, 58, 123_456), t);
        Assert.Equal("ST3132", Assert.Throws<StrataStorageException>(() => parser.ParseTime("24:00:00")).Code);
        Assert.Equal("ST3132", Assert.Throws<StrataStorageException>(() => parser.ParseTime("12:00:5")).Code);

        ParsedIsoTimestamp naive = parser.ParseTimestamp("2026-05-01 14:30:00");
        Assert.False(naive.HasTimezone);
        Assert.Null(naive.UtcMicroseconds);

        ParsedIsoTimestamp withOffset = parser.ParseTimestamp("2026-05-01T14:30:00.5+02:00");
        Assert.True(withOffset.HasTimezone);
        Assert.Equal(120, withOffset.OffsetMinutes);
        Assert.NotNull(withOffset.UtcMicroseconds);
        Assert.Equal("2026-05-01T12:30:00.500000Z", parser.FormatTimestampOffset(withOffset.UtcMicroseconds.Value, 0));
        Assert.Equal("ST3133", Assert.Throws<StrataStorageException>(() => parser.ParseTimestamp("2026-05-01")).Code);

        SqlInterval dur = parser.ParseDuration("-P1Y2M3DT4H5M6.25S");
        Assert.Equal(-14, dur.Months);
        Assert.Equal(-3, dur.Days);
        Assert.Equal(-(((4L * 3600 + 5 * 60 + 6) * 1_000_000L) + 250_000L), dur.Microseconds);
        Assert.Equal("-P1Y2M3DT4H5M6.25S", Iso8601Parser.FormatIsoDuration(dur));
        Assert.Equal(new SqlInterval(0, 21, 0), parser.ParseDuration("P3W"));

        Assert.Equal("ST3134", Assert.Throws<StrataStorageException>(() => parser.ParseDuration("PT")).Code);
        Assert.Equal("ST3134", Assert.Throws<StrataStorageException>(() => parser.ParseDuration("P1YT")).Code);
        Assert.Equal("ST3134", Assert.Throws<StrataStorageException>(() => parser.ParseDuration("P1D2Y")).Code);
        Assert.Equal("ST3134", Assert.Throws<StrataStorageException>(() => parser.ParseDuration("P1W2D")).Code);
    }

    [Fact]
    public void DatePartExtractor_ExtractDateTruncAndDateBin_ShouldMatchSqlSemantics()
    {
        DatePartExtractor ext = new();
        TimestampUtcConverter utc = new();

        SqlDate y2k = new(2000, 12, 31);
        Assert.Equal(20.0, ext.Extract("century", y2k));
        Assert.Equal(21.0, ext.Extract("century", new SqlDate(2001, 1, 1)));
        Assert.Equal(2.0, ext.Extract("millennium", y2k));
        Assert.Equal(3.0, ext.Extract("millennium", new SqlDate(2001, 1, 1)));
        Assert.Equal(200.0, ext.Extract("decade", y2k));
        Assert.Equal(0.0, ext.Extract("dow", y2k));
        Assert.Equal(7.0, ext.Extract("isodow", y2k));
        Assert.Equal(366.0, ext.Extract("doy", y2k));
        Assert.Equal("ST3141", Assert.Throws<StrataStorageException>(() => ext.Extract("hour", y2k)).Code);
        Assert.Equal("ST3142", Assert.Throws<StrataStorageException>(() => ext.Extract("timezone", new SqlTimestamp(y2k, 12, 0, 0))).Code);

        long tsUtc = utc.ToEpochMicroseconds(new SqlTimestamp(2026, 5, 10, 1, 0, 0, 456_789));
        Assert.Equal(-19800.0, ext.Extract(DatePartField.Timezone, tsUtc, -330));
        Assert.Equal(-5.0, ext.Extract(DatePartField.TimezoneHour, tsUtc, -330));
        Assert.Equal(-30.0, ext.Extract(DatePartField.TimezoneMinute, tsUtc, -330));
        Assert.Equal(0.456789, ext.Extract(DatePartField.Second, tsUtc, 0), 6);
        Assert.Equal(456.789, ext.Extract(DatePartField.Millisecond, tsUtc, 0), 3);

        SqlInterval iv = TimeIntervalArithmetic.FromComponents(years: 1, months: 7, days: 2, hours: 3, minutes: 4, seconds: 5, microseconds: 500_000);
        Assert.Equal(1.0, ext.Extract(DatePartField.Year, iv));
        Assert.Equal(7.0, ext.Extract(DatePartField.Month, iv));
        Assert.Equal(3.0, ext.Extract(DatePartField.Quarter, iv));
        Assert.Equal(5.5, ext.Extract(DatePartField.Second, iv), 6);
        Assert.Equal("ST3143", Assert.Throws<StrataStorageException>(() => ext.Extract(DatePartField.IsoDayOfWeek, iv)).Code);

        SqlTimestamp ts = new(2026, 1, 1, 15, 42, 33, 987_654);
        Assert.Equal(new SqlTimestamp(2025, 12, 29, 0, 0, 0, 0), ext.DateTrunc("week", ts));
        Assert.Equal(new SqlTimestamp(2001, 1, 1, 0, 0, 0, 0), ext.DateTrunc("century", ts));
        Assert.Equal(new SqlTimestamp(2020, 1, 1, 0, 0, 0, 0), ext.DateTrunc("decade", ts));
        Assert.Equal(new SqlTimestamp(2026, 1, 1, 15, 42, 33, 987_000), ext.DateTrunc("ms", ts));
        Assert.Equal("ST3144", Assert.Throws<StrataStorageException>(() => ext.DateTrunc("dow", ts)).Code);

        long truncSp = ext.DateTruncInZone(DatePartField.Day, tsUtc, "America/Sao_Paulo");
        Assert.Equal(utc.ToEpochMicroseconds(new SqlTimestamp(2026, 5, 9, 3, 0, 0)), truncSp);

        SqlInterval binStride = TimeIntervalArithmetic.FromComponents(minutes: 15);
        long preEpochSample = -1_000_000L;
        long binned = ext.DateBin(binStride, preEpochSample, 0L);
        Assert.Equal(new SqlTimestamp(1969, 12, 31, 23, 45, 0), utc.FromEpochMicroseconds(binned));
        Assert.Equal("ST3145", Assert.Throws<StrataStorageException>(() => ext.DateBin(new SqlInterval(1, 0, 0), 0L)).Code);
        Assert.Equal("ST3146", Assert.Throws<StrataStorageException>(() => ext.DateBin(SqlInterval.Zero, 0L)).Code);
    }
}

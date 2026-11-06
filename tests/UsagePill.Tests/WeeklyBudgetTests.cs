using UsagePill.Core;
using UsagePill.Pacing;

namespace UsagePill.Tests;

public class WeeklyBudgetTests
{
    private static readonly TimeZoneInfo Central = TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time");

    private static DateTimeOffset Cst(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, TimeSpan.FromHours(-6));

    private static DateTimeOffset Cdt(int month, int day, int hour) => new(2026, month, day, hour, 0, 0, TimeSpan.FromHours(-5));

    private static SpendInfo Spend(decimal used, decimal limit) => new(used, limit, "USD", Severity.Normal);

    /// <summary>Feeds the readings into a ledger the way SpendTracker does, then computes the weekly budget at the last one.</summary>
    private static WeeklyBudget Weekly(decimal limit, params (DateTimeOffset At, decimal Used)[] readings)
    {
        var ledger = SpendLedger.Empty;
        SpendMonth month = null!;
        var today = 0;
        foreach (var (at, used) in readings)
        {
            month = SpendMonth.Containing(at, Central);
            today = month.IndexOf(at);
            ledger = ledger.Record(Spend(used, limit), month.Span.Start, month.Days[today].Date);
        }
        return WeeklyBudget.Compute(Spend(readings[^1].Used, limit), ledger, month, today);
    }

    [Fact]
    public void AFullWeekIsTheCapTimesSevenOverTheDaysInTheMonth()
    {
        // November has 30 budget days: $1000 x 7 / 30. Sunday's last reading is the week's opening.
        var week = Weekly(1000m, (Cst(11, 1, 22), 30m), (Cst(11, 3, 12), 50m));

        Assert.Equal(233.33m, Math.Round(week.Limit, 2));
        Assert.Equal(20m, week.Used);
        Assert.Equal(8, week.WholePercent);
    }

    [Fact]
    public void TheWeekRunsMondayMidnightToSundayLastMinuteInChicagoAndResetsNextMonday()
    {
        var week = Weekly(1000m, (Cst(11, 1, 22), 30m), (Cst(11, 5, 12), 50m));

        Assert.Equal(new DateOnly(2026, 11, 2), week.Monday);
        Assert.Equal(Cst(11, 2, 0), week.Start);
        Assert.Equal(Cst(11, 8, 23) + TimeSpan.FromMinutes(59), week.End);
        Assert.Equal(Cst(11, 9, 0), week.ResetsAt);
    }

    [Fact]
    public void TheWeekBoundariesFollowChicagoAcrossTheEndOfDaylightTime()
    {
        // Mon Oct 26 is CDT, Mon Nov 2 is CST: the week is an hour longer than 7 x 24h.
        var week = Weekly(1000m, (Cdt(10, 28, 12), 50m));

        Assert.Equal(Cdt(10, 26, 0), week.Start);
        Assert.Equal(Cst(11, 2, 0), week.ResetsAt);
        Assert.Equal(Cst(11, 1, 23) + TimeSpan.FromMinutes(59), week.End);
    }

    [Fact]
    public void AQuietDayPassesItsUnusedShareForwardAndTheLimitStaysTheWeeks()
    {
        // Nothing spent Monday: by Tuesday one day of the week's allowance (233.33 / 7) is carried.
        var week = Weekly(1000m, (Cst(11, 1, 22), 30m), (Cst(11, 2, 22), 30m), (Cst(11, 3, 12), 30m));

        Assert.Equal(233.33m, Math.Round(week.Limit, 2));
        Assert.Equal(33.33m, Math.Round(week.CarriedOver, 2));
    }

    [Fact]
    public void AnExpensiveDayBorrowsFromTheLaterDays()
    {
        // $30 spent Monday against a 33.33 daily allowance: 3.33 is left to carry.
        var week = Weekly(1000m, (Cst(11, 1, 22), 30m), (Cst(11, 2, 22), 60m), (Cst(11, 3, 12), 60m));
        Assert.Equal(3.33m, Math.Round(week.CarriedOver, 2));

        // $100 spent Monday: 66.67 is already borrowed from the rest of the week.
        var over = Weekly(1000m, (Cst(11, 1, 22), 30m), (Cst(11, 2, 22), 130m), (Cst(11, 3, 12), 130m));
        Assert.Equal(-66.67m, Math.Round(over.CarriedOver, 2));
    }

    [Fact]
    public void ThePercentIsNotCappedAtOneHundred()
    {
        var week = Weekly(1000m, (Cst(11, 1, 22), 30m), (Cst(11, 3, 12), 280m));

        Assert.Equal(107, week.WholePercent);
    }

    [Fact]
    public void MondayStartsAFreshWeekWithNothingCarriedFromTheLastOne()
    {
        // The week of Nov 2 used 120 of 233.33, leaving 113 unused. Monday Nov 9 must not inherit it.
        var week = Weekly(1000m, (Cst(11, 1, 22), 30m), (Cst(11, 8, 22), 150m), (Cst(11, 9, 9), 155m));

        Assert.Equal(new DateOnly(2026, 11, 9), week.Monday);
        Assert.Equal(5m, week.Used);
        Assert.Equal(233.33m, Math.Round(week.Limit, 2));
        Assert.Equal(0m, week.CarriedOver);
    }

    [Fact]
    public void AWeekThatStraddlesTheCapsResetCountsOnlyItsPartInsideTheBudgetMonth()
    {
        // December's cap starts at 18:00 Chicago on Monday Nov 30. The week's part inside December
        // is 6 days 6 hours of December's 31 days; the week still resets on Monday Dec 7.
        var week = Weekly(1000m, (Cst(11, 30, 20), 5m), (Cst(12, 3, 12), 25m));

        Assert.Equal(201.61m, Math.Round(week.Limit, 2));
        Assert.Equal(25m, week.Used);
        Assert.Equal(new DateOnly(2026, 11, 30), week.Monday);
        Assert.Equal(Cst(11, 30, 0), week.Start);
        Assert.Equal(Cst(12, 7, 0), week.ResetsAt);
    }
}

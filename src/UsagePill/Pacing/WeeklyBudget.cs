using UsagePill.Core;

namespace UsagePill.Pacing;

/// <summary>
/// The Enterprise cap budgeted per week. This is derived, not an official limit: the usage
/// endpoint reports a monthly cap only (see the README).
///
/// A week runs Monday 00:00 to Sunday 23:59 in America/Chicago, a calendar week and not a rolling
/// seven days. Its limit is the monthly cap pro rata for the week's time inside the budget month,
/// so a full week is cap x 7 / days in the month. The limit is for the week as a whole: a day that
/// spends less than its pro rata share passes the rest forward to the later days of the week
/// (<see cref="CarriedOver"/>), and everything, the limit and that carry-over alike, starts fresh
/// on Monday 00:00. Unused budget never carries from one week into the next.
/// </summary>
public sealed record WeeklyBudget(
    decimal Used,
    decimal Limit,
    decimal CarriedOver,
    DateOnly Monday,
    DateTimeOffset Start,
    DateTimeOffset ResetsAt)
{
    /// <summary>Not capped. A limit of zero or less (the cap is zero) reads as 100.</summary>
    public double Percent => Limit > 0 ? (double)(Used / Limit * 100) : 100;

    /// <summary>The whole number shown for the week, floored like the pace rings.</summary>
    public int WholePercent => (int)Math.Floor(Math.Clamp(Percent, 0, 999));

    /// <summary>The last minute of the week: Sunday 23:59, one minute before <see cref="ResetsAt"/>.</summary>
    public DateTimeOffset End => ResetsAt.AddMinutes(-1);

    /// <summary>The week boundaries are Chicago's whatever the machine's zone is.</summary>
    public static TimeZoneInfo Zone { get; } = FindChicago();

    /// <summary>
    /// The week containing day <paramref name="today"/> of <paramref name="month"/>. The week is
    /// found by the month's local date (the ledger's own calendar); its boundaries are Chicago
    /// midnights. <paramref name="ledger"/> must already hold <paramref name="spend"/>.
    /// </summary>
    public static WeeklyBudget Compute(SpendInfo spend, SpendLedger ledger, SpendMonth month, int today)
    {
        var date = month.Days[today].Date;
        var monday = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        var start = Midnight(monday);
        var resets = Midnight(monday.AddDays(7));

        // A week that straddles the cap's reset counts only the part inside this budget month.
        var windowStart = Later(start, month.Span.Start);
        var windowEnd = Earlier(resets, month.Span.End);
        var first = 0;
        while (month.Days[first].Date < monday) first++;

        var share = (decimal)(windowEnd - windowStart).Ticks / (month.Span.End - month.Span.Start).Ticks;
        var limit = spend.Limit * share;

        var openingWeek = SpendBudget.Opening(spend, ledger, month, first);
        var openingToday = SpendBudget.Opening(spend, ledger, month, today);
        var elapsed = (decimal)(Later(month.Days[today].Span.Start, windowStart) - windowStart).Ticks / (windowEnd - windowStart).Ticks;
        var carriedOver = limit * elapsed - (openingToday - openingWeek);

        return new WeeklyBudget(spend.Used - openingWeek, limit, carriedOver, monday, start, resets);
    }

    private static DateTimeOffset Midnight(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        while (Zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        var offset = Zone.IsAmbiguousTime(local) ? Zone.GetAmbiguousTimeOffsets(local).Max() : Zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Earlier(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static TimeZoneInfo FindChicago()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time");
        }
    }
}

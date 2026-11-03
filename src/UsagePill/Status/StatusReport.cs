using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UsagePill.Core;
using UsagePill.Pacing;
using UsagePill.Ui;

namespace UsagePill.Status;

/// <summary>Spend figures for the status output. Today's pair is only known for a spend-only account.</summary>
public sealed record StatusSpend(decimal? Today, decimal? TodayShare, decimal MonthUsed, decimal MonthLimit, string Currency);

/// <summary>What one usage reading says, before it is compared with any threshold.</summary>
public sealed record StatusData(int Percent, string Kind, StatusSpend? Spend, DateTimeOffset? ResetsAt, DateTimeOffset CapturedAt)
{
    public const string SessionKind = "session";
    public const string SpendTodayKind = "spend_today";

    private static decimal? Cents(decimal? amount) => amount is { } value ? Math.Round(value, 2) : null;

    private static decimal Cents(decimal amount) => Math.Round(amount, 2);

    /// <summary>The same headline the tray shows. Null when the snapshot has nothing to show.</summary>
    public static StatusData? From(UsageSnapshot snapshot, SpendBudget? budget)
    {
        if (LimitDisplay.HeadlinePercent(snapshot, budget) is not { } percent) return null;

        var spendOnly = snapshot.IsSpendOnly;
        var spend = snapshot.Spend is { } s
            ? new StatusSpend(Cents(budget?.Today.Spent), Cents(budget?.Today.Share), Cents(s.Used), Cents(s.Limit), s.Currency)
            : null;
        var resets = spendOnly ? budget?.ResetsAt : snapshot.Find(LimitKind.Session)?.ResetsAt;
        return new StatusData(percent, spendOnly ? SpendTodayKind : SessionKind, spend, resets, snapshot.CapturedAt);
    }
}

/// <summary>
/// The status CLI's result: a reading compared with the webhook thresholds, or an error. Holds
/// nothing secret: no key, no token, no URL.
/// </summary>
public sealed record StatusReport(
    StatusData? Data,
    IReadOnlyList<int> Thresholds,
    IReadOnlyList<int> CrossedToday,
    IReadOnlyList<int> FiredToday,
    string? Error)
{
    public const int Warn = 80;
    public const int Full = 100;

    public bool Ok => Error is null && Data is not null;

    /// <summary>0 under 80, 1 at 80 and over, 2 at 100 and over, 3 on an error or no data. Fixed, whatever thresholds the webhook uses.</summary>
    public int ExitCode => !Ok ? 3 : Data!.Percent >= Full ? 2 : Data.Percent >= Warn ? 1 : 0;

    public static StatusReport Failure(string error, IReadOnlyList<int> thresholds) =>
        new(null, thresholds, Array.Empty<int>(), Array.Empty<int>(), error);

    /// <summary>
    /// <paramref name="fired"/> is what the webhook already posted today. A threshold also counts as
    /// crossed when the reading is at or over it now, so the answer holds with the webhook off.
    /// </summary>
    public static StatusReport Build(StatusData data, IReadOnlyList<int> thresholds, IReadOnlyList<int> fired)
    {
        var crossed = thresholds.Where(t => data.Percent >= t).Concat(fired).Distinct().Order().ToArray();
        return new StatusReport(data, thresholds, crossed, fired, null);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public string ToJson(TimeZoneInfo zone)
    {
        var data = Data;
        return JsonSerializer.Serialize(new JsonShape(
            Ok,
            ExitCode,
            data?.Percent,
            data?.Kind,
            data?.ResetsAt is { } r ? Stamp(r, zone) : null,
            data is null ? null : Stamp(data.CapturedAt, zone),
            data?.Spend,
            Thresholds,
            CrossedToday,
            FiredToday,
            Error), JsonOptions);
    }

    public string ToText(TimeZoneInfo zone)
    {
        if (!Ok) return "Usage Pill: " + (Error ?? "no data") + "\n";

        var data = Data!;
        var text = new StringBuilder();
        text.Append("Usage Pill: ")
            .Append(data.Kind == StatusData.SessionKind ? "session " : "today ")
            .Append(data.Percent.ToString(CultureInfo.InvariantCulture)).Append('%');
        if (data.ResetsAt is { } resets) text.Append(", resets ").Append(Stamp(resets, zone));
        text.Append('\n');

        if (data.Spend is { } spend)
        {
            if (spend.Today is { } today && spend.TodayShare is { } share)
            {
                text.Append("Spend today: ").Append(Money(today)).Append(" of ").Append(Money(share)).Append(' ').Append(spend.Currency).Append('\n');
            }
            text.Append("Spend this month: ").Append(Money(spend.MonthUsed)).Append(" of ").Append(Money(spend.MonthLimit)).Append(' ').Append(spend.Currency).Append('\n');
        }

        text.Append("Thresholds ").Append(string.Join(", ", Thresholds)).Append(" crossed today: ")
            .Append(CrossedToday.Count == 0 ? "none" : string.Join(", ", CrossedToday)).Append('\n');
        return text.ToString();
    }

    private static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string Stamp(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private sealed record JsonShape(
        bool Ok,
        int ExitCode,
        int? HeadlinePercent,
        string? HeadlineKind,
        string? ResetsAt,
        string? CapturedAt,
        StatusSpend? Spend,
        IReadOnlyList<int> Thresholds,
        IReadOnlyList<int> CrossedToday,
        IReadOnlyList<int> FiredToday,
        string? Error);
}

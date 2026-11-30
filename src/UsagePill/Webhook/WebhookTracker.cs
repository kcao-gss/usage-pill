using System.Globalization;
using System.IO;
using System.Text.Json;
using UsagePill.Settings;

namespace UsagePill.Webhook;

/// <summary>
/// The outcome of the most recent post, real or test. <see cref="Error"/> is a status or exception
/// type, never a message. <see cref="Window"/> is "daily" or "weekly"; a state file from before the
/// weekly window existed has none, and every post then was a daily one.
/// </summary>
public sealed record WebhookLastSent(string At, int Threshold, bool Ok, int? Status, string? Error, bool Test, string Window = WebhookWindow.Daily);

/// <summary>The two windows a push can describe. The payload carries the name as <c>window</c>.</summary>
public static class WebhookWindow
{
    public const string Daily = "daily";
    public const string Weekly = "weekly";
}

/// <summary>
/// The days of the pill's "This week" week, first to last inclusive. The state file names a week by
/// its first day (<see cref="Key"/>). The earlier build named it by the calendar Monday instead, and
/// the two differ whenever the short-week merge makes the ring's week start earlier than that
/// Monday (Nov 23-30 against a Monday of Nov 30). <see cref="Covers"/> treats any key that is a day
/// inside the week as this week, so an upgrade or a key-format change cannot refire what was already sent.
/// </summary>
public readonly record struct WeekDays(DateOnly First, DateOnly Last)
{
    /// <summary>The state file's name for the week: its first day's date.</summary>
    public string Key => First.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>True for a stored key that is a valid date from <see cref="First"/> to <see cref="Last"/>. An empty, unparseable or out-of-range key is some other week.</summary>
    public bool Covers(string key) =>
        DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
        && day >= First && day <= Last;
}

/// <summary>
/// Which thresholds have fired, and on which local day, plus the last post's outcome. The weekly
/// pair is the same for the pill's "This week" week, named by its first day's date. A state file from before
/// the weekly window existed has neither, which reads as nothing fired this week.
/// </summary>
public sealed record WebhookState(
    string Day,
    IReadOnlyList<int> Fired,
    WebhookLastSent? LastSent = null,
    string Week = "",
    IReadOnlyList<int>? WeeklyFired = null)
{
    public static readonly WebhookState Empty = new("", Array.Empty<int>());
}

/// <summary>
/// Persists <see cref="WebhookState"/> next to settings.json so a restart does not refire. The
/// tracker (UI thread) and the poster (background thread) both write it, so every change goes
/// through <see cref="Update"/> under one lock.
/// </summary>
public sealed class WebhookStateStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly object _gate = new();
    private WebhookState? _state;

    public WebhookStateStore(string path) => _path = path;

    public static string DefaultPath() => DataDir.FilePath("webhook-state.json");

    public WebhookState Load()
    {
        lock (_gate) return _state ??= ReadDisk();
    }

    /// <summary>Applies <paramref name="change"/>; saves only if it returned a different state.</summary>
    public WebhookState Update(Func<WebhookState, WebhookState> change)
    {
        lock (_gate)
        {
            var before = _state ??= ReadDisk();
            var after = change(before);
            if (ReferenceEquals(before, after)) return before;

            _state = after;
            try
            {
                AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(after, Options));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Best effort: a locked file must not crash the app. Worst case is a refire after restart.
            }
            return after;
        }
    }

    private WebhookState ReadDisk()
    {
        try
        {
            var state = JsonSerializer.Deserialize<WebhookState>(File.ReadAllText(_path), Options);
            return state?.Day is not null && state.Fired is not null ? state : WebhookState.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return WebhookState.Empty;
        }
    }

    /// <summary>The local calendar day, as the state file records it.</summary>
    public static string DayOf(DateTimeOffset now, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The thresholds already fired on the local day of <paramref name="now"/>.</summary>
    public IReadOnlyList<int> FiredOn(DateTimeOffset now, TimeZoneInfo zone)
    {
        var state = Load();
        return state.Day == DayOf(now, zone) ? state.Fired : Array.Empty<int>();
    }

    /// <summary>The weekly thresholds already fired in <paramref name="week"/>, under its own key or an older key that falls inside it.</summary>
    public IReadOnlyList<int> WeeklyFiredIn(WeekDays week)
    {
        var state = Load();
        return week.Covers(state.Week) ? state.WeeklyFired ?? Array.Empty<int>() : Array.Empty<int>();
    }
}

/// <summary>
/// Decides which thresholds a reading newly crosses. Each threshold fires once per local day;
/// the first reading of a new day starts a clean slate. A reading that drops back under a
/// threshold does not re-arm it until the day rolls over.
/// </summary>
public sealed class WebhookTracker
{
    private readonly IReadOnlyList<int> _thresholds;
    private readonly WebhookStateStore _store;
    private readonly TimeZoneInfo _zone;

    public WebhookTracker(IReadOnlyList<int> thresholds, WebhookStateStore store, TimeZoneInfo zone)
    {
        _thresholds = thresholds;
        _store = store;
        _zone = zone;
    }

    /// <summary>The thresholds <paramref name="percent"/> newly crosses at <paramref name="now"/>, ascending. Persists before returning.</summary>
    public IReadOnlyList<int> Crossed(int percent, DateTimeOffset now)
    {
        var day = WebhookStateStore.DayOf(now, _zone);
        IReadOnlyList<int> crossed = Array.Empty<int>();

        _store.Update(state =>
        {
            var fired = state.Day == day ? state.Fired : Array.Empty<int>();
            crossed = _thresholds.Where(t => percent >= t && !fired.Contains(t)).Order().ToArray();
            if (crossed.Count == 0 && state.Day == day) return state;
            return state with { Day = day, Fired = fired.Concat(crossed).Order().ToArray() };
        });
        return crossed;
    }

    /// <summary>
    /// The weekly thresholds <paramref name="percent"/> newly crosses in <paramref name="week"/>,
    /// ascending. Each fires once per week; the next week starts a clean slate, and a reading that
    /// drops back does not re-arm a threshold before then. A stored week key that falls inside
    /// <paramref name="week"/> is the same week under an older name (see <see cref="WeekDays.Covers"/>),
    /// so its fired list carries over and the key is rewritten to the current one. Persists before returning.
    /// </summary>
    public IReadOnlyList<int> CrossedWeekly(int percent, WeekDays week)
    {
        IReadOnlyList<int> crossed = Array.Empty<int>();

        _store.Update(state =>
        {
            var fired = week.Covers(state.Week) ? state.WeeklyFired ?? Array.Empty<int>() : Array.Empty<int>();
            crossed = WebhookConfig.WeeklyThresholds.Where(t => percent >= t && !fired.Contains(t)).Order().ToArray();
            if (crossed.Count == 0 && state.Week == week.Key) return state;
            return state with { Week = week.Key, WeeklyFired = fired.Concat(crossed).Order().ToArray() };
        });
        return crossed;
    }
}

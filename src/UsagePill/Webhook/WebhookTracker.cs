using System.Globalization;
using System.IO;
using System.Text.Json;
using UsagePill.Settings;

namespace UsagePill.Webhook;

/// <summary>The outcome of the most recent post, real or test. <see cref="Error"/> is a status or exception type, never a message.</summary>
public sealed record WebhookLastSent(string At, int Threshold, bool Ok, int? Status, string? Error, bool Test);

/// <summary>Which thresholds have fired, and on which local day, plus the last post's outcome.</summary>
public sealed record WebhookState(string Day, IReadOnlyList<int> Fired, WebhookLastSent? LastSent = null)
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
}

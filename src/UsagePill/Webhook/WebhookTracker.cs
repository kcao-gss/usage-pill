using System.Globalization;
using System.IO;
using System.Text.Json;
using UsagePill.Settings;

namespace UsagePill.Webhook;

/// <summary>Which thresholds have fired, and on which local day.</summary>
public sealed record WebhookState(string Day, IReadOnlyList<int> Fired)
{
    public static readonly WebhookState Empty = new("", Array.Empty<int>());
}

/// <summary>Persists <see cref="WebhookState"/> next to settings.json so a restart does not refire.</summary>
public sealed class WebhookStateStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _path;

    public WebhookStateStore(string path) => _path = path;

    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "usage-pill",
        "webhook-state.json");

    public WebhookState Load()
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

    public void Save(WebhookState state)
    {
        try
        {
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(state, Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: a locked file must not crash the app. Worst case is a refire after restart.
        }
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
    private WebhookState _state;

    public WebhookTracker(IReadOnlyList<int> thresholds, WebhookStateStore store, TimeZoneInfo zone)
    {
        _thresholds = thresholds;
        _store = store;
        _zone = zone;
        _state = store.Load();
    }

    /// <summary>The thresholds <paramref name="percent"/> newly crosses at <paramref name="now"/>, ascending. Persists before returning.</summary>
    public IReadOnlyList<int> Crossed(int percent, DateTimeOffset now)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime)
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var fired = _state.Day == day ? _state.Fired : Array.Empty<int>();

        var crossed = _thresholds.Where(t => percent >= t && !fired.Contains(t)).Order().ToArray();
        if (crossed.Length == 0 && _state.Day == day) return crossed;

        _state = new WebhookState(day, fired.Concat(crossed).Order().ToArray());
        _store.Save(_state);
        return crossed;
    }
}

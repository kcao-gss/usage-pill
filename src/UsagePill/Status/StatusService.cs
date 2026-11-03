using System.IO;
using System.Text.Json;
using UsagePill.Core;
using UsagePill.Pacing;
using UsagePill.Settings;
using UsagePill.Ui;
using UsagePill.Webhook;

namespace UsagePill.Status;

/// <summary>
/// A short-lived copy of the last reading, so an agent that polls the CLI in a loop does not turn
/// into a request storm against the usage endpoint (which answers over-eager callers with an
/// hours-long 429). Holds the reading only, nothing secret.
/// </summary>
public sealed class StatusCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private readonly string _path;
    private readonly TimeSpan _ttl;

    public StatusCache(string path, TimeSpan ttl)
    {
        _path = path;
        _ttl = ttl;
    }

    public static string DefaultPath() => DataDir.FilePath("status-cache.json");

    public StatusData? Read(DateTimeOffset now)
    {
        try
        {
            var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(_path), Options);
            return entry?.Data is { } data && entry.FetchedAt <= now && now - entry.FetchedAt < _ttl ? data : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public void Write(StatusData data, DateTimeOffset now)
    {
        try
        {
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(new Entry(now, data), Options));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best effort: without a cache the next call just fetches again.
        }
    }

    private sealed record Entry(DateTimeOffset FetchedAt, StatusData Data);
}

/// <summary>Builds a <see cref="StatusReport"/> from the same provider and logic the tray uses.</summary>
public sealed class StatusService
{
    private readonly Func<CancellationToken, Task<UsageSnapshot>> _fetch;
    private readonly SpendLedgerStore _ledger;
    private readonly WebhookStateStore _webhookState;
    private readonly Func<IReadOnlyList<int>> _thresholds;
    private readonly StatusCache _cache;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;

    public StatusService(
        Func<CancellationToken, Task<UsageSnapshot>> fetch,
        SpendLedgerStore ledger,
        WebhookStateStore webhookState,
        Func<IReadOnlyList<int>> thresholds,
        StatusCache cache,
        TimeProvider time,
        TimeZoneInfo zone)
    {
        _fetch = fetch;
        _ledger = ledger;
        _webhookState = webhookState;
        _thresholds = thresholds;
        _cache = cache;
        _time = time;
        _zone = zone;
    }

    public async Task<StatusReport> RunAsync(bool fresh, CancellationToken ct)
    {
        var thresholds = _thresholds();
        var now = _time.GetUtcNow();

        var data = fresh ? null : _cache.Read(now);
        if (data is null)
        {
            try
            {
                var snapshot = await _fetch(ct).ConfigureAwait(false);
                var budget = new SpendTracker(_ledger, _zone, persist: false).Update(new UsageState(UsageStatus.Ok, snapshot, null, null));
                data = StatusData.From(snapshot, budget);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                return StatusReport.Failure(Describe(e), thresholds);
            }

            if (data is null) return StatusReport.Failure("no usage data", thresholds);
            _cache.Write(data, now);
        }

        return StatusReport.Build(data, thresholds, _webhookState.FiredOn(now, _zone));
    }

    /// <summary>A fixed phrase per failure kind. Never the exception's own message: it could carry a path or a token fragment.</summary>
    public static string Describe(Exception e) => e switch
    {
        NoCredentialsException => LimitDisplay.NoCredentialsMessage,
        AuthExpiredException => LimitDisplay.AuthExpiredMessage,
        MissingScopeException => LimitDisplay.MissingScopeMessage,
        RateLimitedException => "usage endpoint rate limited, try again later",
        _ => "could not read usage (" + e.GetType().Name + ")",
    };
}

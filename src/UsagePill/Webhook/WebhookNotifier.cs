using UsagePill.Pacing;

namespace UsagePill.Webhook;

/// <summary>
/// Glue between the pill and the webhook: watches the headline percentage and posts newly
/// crossed thresholds in the background. <see cref="Observe"/> never blocks the caller. The
/// config can be swapped at runtime by the settings page.
/// </summary>
public sealed class WebhookNotifier
{
    private sealed record Active(WebhookConfig Config, WebhookTracker Tracker);

    private readonly WebhookStateStore _store;
    private readonly WebhookClient _client;
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;
    private volatile Active? _active;

    public WebhookNotifier(WebhookConfig? config, WebhookStateStore store, WebhookClient client, TimeProvider time, TimeZoneInfo zone)
    {
        _store = store;
        _client = client;
        _time = time;
        _zone = zone;
        Reconfigure(config);
    }

    public bool Enabled => _active is not null;

    /// <summary>Swaps in a new config (null turns the feature off). Today's fired state is kept.</summary>
    public void Reconfigure(WebhookConfig? config) =>
        _active = config is null ? null : new Active(config, new WebhookTracker(config.Thresholds, _store, _zone));

    /// <summary>
    /// Call on the UI thread with the number the pill shows (null when it shows no data) and, for a
    /// spend-only account, the weekly budget. Posts every newly crossed daily threshold with
    /// window "daily" and every newly crossed weekly threshold (50, 80, 100) with window "weekly".
    /// </summary>
    public Task? Observe(int? percent, WeeklyBudget? weekly = null)
    {
        if (_active is not { } active) return null;

        var now = _time.GetLocalNow();
        var posts = new List<(int Percent, int Threshold, string Window)>();
        if (percent is { } shown)
        {
            posts.AddRange(active.Tracker.Crossed(shown, now).Select(t => (shown, t, WebhookWindow.Daily)));
        }
        if (weekly is not null)
        {
            var week = weekly.WholePercent;
            posts.AddRange(active.Tracker.CrossedWeekly(week, weekly.Monday).Select(t => (week, t, WebhookWindow.Weekly)));
        }
        if (posts.Count == 0) return null;

        return Task.Run(async () =>
        {
            foreach (var (shownPercent, threshold, window) in posts)
            {
                var result = await _client.PostAsync(active.Config, new WebhookPayload(shownPercent, threshold, WebhookPayload.Stamp(now), Window: window)).ConfigureAwait(false);
                Record(now, threshold, result, test: false, window);
            }
        });
    }

    /// <summary>
    /// Posts a clearly marked test payload (threshold 0, test true), retried like a real post.
    /// <paramref name="config"/> overrides the active config so the settings page can test what is
    /// typed in the form before it is saved.
    /// </summary>
    public async Task<WebhookResult> SendTestAsync(int? percent, WebhookConfig? config = null)
    {
        config ??= _active?.Config;
        if (config is null) return new WebhookResult(false, null, "not configured");

        var now = _time.GetLocalNow();
        var payload = new WebhookPayload(percent ?? 0, 0, WebhookPayload.Stamp(now)) { Test = true };
        var result = await Task.Run(() => _client.PostAsync(config, payload)).ConfigureAwait(false);
        Record(now, 0, result, test: true, WebhookWindow.Daily);
        return result;
    }

    private void Record(DateTimeOffset at, int threshold, WebhookResult result, bool test, string window) =>
        _store.Update(state => state with
        {
            LastSent = new WebhookLastSent(WebhookPayload.Stamp(at), threshold, result.Ok, result.Status, result.Error, test, window),
        });
}

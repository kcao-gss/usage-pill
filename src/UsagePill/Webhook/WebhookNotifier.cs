using UsagePill.Core;

namespace UsagePill.Webhook;

/// <summary>
/// Glue between the pill and the webhook: watches the headline percentage and posts newly
/// crossed thresholds in the background. <see cref="Observe"/> never blocks the caller.
/// </summary>
public sealed class WebhookNotifier
{
    private readonly WebhookConfig? _config;
    private readonly WebhookTracker? _tracker;
    private readonly WebhookClient _client;
    private readonly TimeProvider _time;

    public WebhookNotifier(WebhookConfig? config, WebhookStateStore store, WebhookClient client, TimeProvider time, TimeZoneInfo zone)
    {
        _config = config;
        _client = client;
        _time = time;
        if (config is not null) _tracker = new WebhookTracker(config.Thresholds, store, zone);
    }

    public bool Enabled => _config is not null;

    /// <summary>Call on the UI thread with the number the pill shows; null when it shows no data.</summary>
    public Task? Observe(int? percent)
    {
        if (_config is null || _tracker is null || percent is not { } shown) return null;

        var now = _time.GetLocalNow();
        var crossed = _tracker.Crossed(shown, now);
        if (crossed.Count == 0) return null;

        var config = _config;
        return Task.Run(async () =>
        {
            foreach (var threshold in crossed)
            {
                await _client.PostAsync(config, new WebhookPayload(shown, threshold, WebhookPayload.Stamp(now))).ConfigureAwait(false);
            }
        });
    }

    /// <summary>Posts a clearly marked test payload (threshold 0, test true). Retried like a real post.</summary>
    public async Task<WebhookResult> SendTestAsync(int? percent)
    {
        if (_config is null) return new WebhookResult(false, "not configured");

        var payload = new WebhookPayload(percent ?? 0, 0, WebhookPayload.Stamp(_time.GetLocalNow())) { Test = true };
        return await Task.Run(() => _client.PostAsync(_config, payload)).ConfigureAwait(false);
    }
}

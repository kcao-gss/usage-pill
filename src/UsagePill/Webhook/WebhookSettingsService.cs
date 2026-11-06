using System.Globalization;
using UsagePill.Settings;

namespace UsagePill.Webhook;

/// <summary>What the settings page shows. The key itself is never in here, only whether one is stored.</summary>
public sealed record WebhookView(
    string Url,
    bool KeySet,
    string Thresholds,
    bool Enabled,
    bool UrlFromEnv,
    bool KeyFromEnv,
    bool ThresholdsFromEnv,
    bool Active,
    WebhookLastSent? Last);

/// <summary>What the form holds. <see cref="NewKey"/> is null or empty to keep the stored key.</summary>
public sealed record WebhookEdit(string Url, string? NewKey, string Thresholds, bool Enabled);

/// <summary>
/// Everything the settings page does with the webhook, with no UI in it: read the saved config
/// for display, validate and save an edit, and send a test with the form's values.
/// </summary>
public sealed class WebhookSettingsService
{
    private readonly WebhookConfigStore _config;
    private readonly string _configPath;
    private readonly WebhookStateStore _state;
    private readonly WebhookNotifier _notifier;
    private readonly Func<string, string?> _env;

    public WebhookSettingsService(string configPath, WebhookStateStore state, WebhookNotifier notifier, Func<string, string?> env)
    {
        _configPath = configPath;
        _config = new WebhookConfigStore(configPath);
        _state = state;
        _notifier = notifier;
        _env = env;
    }

    public WebhookView Read()
    {
        var file = _config.Load();
        return new WebhookView(
            Url: file.Url ?? "",
            KeySet: !string.IsNullOrWhiteSpace(file.Key),
            Thresholds: string.Join(", ", file.Thresholds is { Length: > 0 } ? file.Thresholds : WebhookConfig.DefaultThresholds),
            Enabled: file.Enabled != false,
            UrlFromEnv: IsSet(WebhookConfig.UrlVar),
            KeyFromEnv: IsSet(WebhookConfig.KeyVar),
            ThresholdsFromEnv: IsSet(WebhookConfig.ThresholdsVar),
            Active: _notifier.Enabled,
            Last: _state.Load().LastSent);
    }

    /// <summary>An error for the user to read, or null when the form is valid.</summary>
    public static string? Validate(WebhookEdit edit)
    {
        var url = edit.Url.Trim();
        if (url.Length > 0 && !WebhookConfig.IsWebUrl(url, out _)) return "URL must start with http:// or https://";
        if (edit.Thresholds.Trim().Length > 0 && WebhookConfig.ParseStrict(edit.Thresholds) is null)
        {
            return $"Thresholds: whole numbers from 1 to {WebhookConfig.MaxThreshold}, comma separated";
        }
        return null;
    }

    /// <summary>Writes webhook.json in its existing schema and applies it to the running pill. Returns a validation error, or null on success.</summary>
    public string? Save(WebhookEdit edit)
    {
        if (Validate(edit) is { } error) return error;

        var current = _config.Load();
        var url = edit.Url.Trim();
        var key = string.IsNullOrWhiteSpace(edit.NewKey) ? current.Key : edit.NewKey.Trim();
        var thresholds = edit.Thresholds.Trim().Length > 0 ? WebhookConfig.ParseStrict(edit.Thresholds)!.ToArray() : null;

        _config.Save(new WebhookFile(url.Length > 0 ? url : null, key, thresholds, edit.Enabled));
        _notifier.Reconfigure(WebhookConfig.Load(_configPath, _env));
        return null;
    }

    /// <summary>Posts a test payload using the form's URL and key (the typed key, else the stored one). Nothing is saved.</summary>
    public async Task<WebhookResult> TestAsync(WebhookEdit edit, int? percent)
    {
        if (Validate(edit) is { } error) return new WebhookResult(false, null, error);

        var url = edit.Url.Trim();
        var key = string.IsNullOrWhiteSpace(edit.NewKey) ? _config.Load().Key : edit.NewKey.Trim();
        if (url.Length == 0 || !WebhookConfig.IsWebUrl(url, out var uri)) return new WebhookResult(false, null, "URL not set");
        if (string.IsNullOrWhiteSpace(key)) return new WebhookResult(false, null, "key not set");

        var thresholds = edit.Thresholds.Trim().Length > 0 ? WebhookConfig.ParseStrict(edit.Thresholds)! : WebhookConfig.DefaultThresholds;
        return await _notifier.SendTestAsync(percent, new WebhookConfig(uri, key, thresholds)).ConfigureAwait(false);
    }

    /// <summary>"2026-11-03 15:20 -06:00, threshold 80, HTTP 200" (or "weekly threshold 80") for display; null when nothing has been sent.</summary>
    public static string? DescribeLast(WebhookLastSent? last)
    {
        if (last is null) return null;
        var threshold = (last.Window == WebhookWindow.Weekly ? "weekly threshold " : "threshold ") + last.Threshold.ToString(CultureInfo.InvariantCulture);
        var what = last.Test ? "test" : threshold;
        var outcome = last.Ok ? "HTTP " + last.Status : "failed: " + (last.Error ?? "unknown");
        var at = DateTimeOffset.TryParse(last.At, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd HH:mm zzz", CultureInfo.InvariantCulture)
            : last.At;
        return $"{at}, {what}, {outcome}";
    }

    /// <summary>"HTTP 200" or "failed, HTTP 502" or "failed: HttpRequestException" for the Send test button.</summary>
    public static string DescribeResult(WebhookResult result) =>
        result.Ok ? "HTTP " + result.Status
        : result.Status is { } status ? "failed, HTTP " + status
        : "failed: " + (result.Error ?? "unknown");

    private bool IsSet(string name) => !string.IsNullOrWhiteSpace(_env(name));
}

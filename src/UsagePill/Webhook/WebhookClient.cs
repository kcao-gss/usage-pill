using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UsagePill.Webhook;

public sealed record WebhookPayload(
    [property: JsonPropertyName("usage_percent")] double UsagePercent,
    [property: JsonPropertyName("threshold")] int Threshold,
    [property: JsonPropertyName("timestamp")] string Timestamp,
    [property: JsonPropertyName("source")] string Source = "usage-pill",
    [property: JsonPropertyName("window")] string Window = WebhookWindow.Daily)
{
    /// <summary>
    /// The money behind <see cref="UsagePercent"/> for a spend-only account: what was spent in the
    /// window and the share it is measured against, so a receiver can see 234 of 530 and not only a
    /// percent. Absent for a session account, whose percent is not a share of money.
    /// </summary>
    [JsonPropertyName("spent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Spent { get; init; }

    [JsonPropertyName("limit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Limit { get; init; }

    [JsonPropertyName("currency")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Currency { get; init; }

    /// <summary>Present only on a test-send, so a receiver can tell it from a real crossing.</summary>
    [JsonPropertyName("test")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Test { get; init; }

    public static string Stamp(DateTimeOffset at) => at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary><see cref="Status"/> is the last HTTP status received (null when no response ever came); <see cref="Error"/> is that status or an exception type name.</summary>
public sealed record WebhookResult(bool Ok, int? Status, string? Error);

/// <summary>
/// Posts payloads with a bearer key. A network error or 5xx is retried with backoff; any other
/// status is final. Failures are reported as a status code or exception type only, never a
/// message, because those can carry the URL.
/// </summary>
public sealed class WebhookClient
{
    public const int MaxAttempts = 3;
    public static readonly TimeSpan BaseDelay = TimeSpan.FromSeconds(2);

    private readonly HttpClient _http;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Action<string> _log;

    public WebhookClient(HttpClient http, Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null)
    {
        _http = http;
        _delay = delay ?? Task.Delay;
        _log = log ?? (message => System.Diagnostics.Trace.WriteLine(message));
    }

    public async Task<WebhookResult> PostAsync(WebhookConfig config, WebhookPayload payload, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(payload);
        string error = "unknown";
        int? status = null;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, config.Url)
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Key);

                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode) return new WebhookResult(true, status, null);

                error = ((int)response.StatusCode).ToString();
                if (status < 500) break;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested)
            {
                error = e.GetType().Name;
                status = null;
            }

            if (attempt < MaxAttempts)
            {
                await _delay(BaseDelay * Math.Pow(2, attempt - 1), ct).ConfigureAwait(false);
            }
        }

        _log("webhook post failed: " + error);
        return new WebhookResult(false, status, error);
    }
}

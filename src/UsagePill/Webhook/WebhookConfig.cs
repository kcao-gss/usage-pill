using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using UsagePill.Settings;

namespace UsagePill.Webhook;

/// <summary>
/// The webhook.json schema. Every field is optional, so a file written before a field existed
/// still loads: no <c>enabled</c> means on, no <c>thresholds</c> means the defaults.
/// </summary>
public sealed record WebhookFile(string? Url, string? Key, int[]? Thresholds, bool? Enabled);

/// <summary>Reads and writes webhook.json. The key lives only here, in plain text, like any other local config secret.</summary>
public sealed class WebhookConfigStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;

    public WebhookConfigStore(string path) => _path = path;

    public static string DefaultPath() => DataDir.FilePath("webhook.json");

    /// <summary>A missing or damaged file is just "not set".</summary>
    public WebhookFile Load()
    {
        try
        {
            return JsonSerializer.Deserialize<WebhookFile>(File.ReadAllText(_path), Options) ?? Blank;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return Blank;
        }
    }

    public void Save(WebhookFile file) => AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(file, Options));

    private static WebhookFile Blank => new(null, null, null, null);
}

/// <summary>
/// Where to push, and at which usage percentages. Null from <see cref="Load"/> means the
/// feature is off: disabled, or no URL or key. Neither value is ever logged or echoed.
/// </summary>
public sealed record WebhookConfig(Uri Url, string Key, IReadOnlyList<int> Thresholds)
{
    public static readonly IReadOnlyList<int> DefaultThresholds = new[] { 80, 100 };

    /// <summary>
    /// The weekly pushes fire at these percentages of the weekly budget. Fixed, not part of
    /// webhook.json, so changing the weekly rule never touches the webhook settings.
    /// </summary>
    public static readonly IReadOnlyList<int> WeeklyThresholds = new[] { 50, 80, 100 };

    public const string UrlVar = "USAGE_PILL_WEBHOOK_URL";
    public const string KeyVar = "USAGE_PILL_WEBHOOK_KEY";
    public const string ThresholdsVar = "USAGE_PILL_WEBHOOK_THRESHOLDS";

    public static string DefaultPath() => WebhookConfigStore.DefaultPath();

    /// <summary>Env vars win over the file, field by field. <c>"enabled": false</c> in the file turns the feature off whatever the env says.</summary>
    public static WebhookConfig? Load(string path, Func<string, string?> env)
    {
        var file = new WebhookConfigStore(path).Load();
        if (file.Enabled == false) return null;

        var url = Pick(env(UrlVar), file.Url);
        var key = Pick(env(KeyVar), file.Key);
        if (url is null || key is null) return null;
        if (!IsWebUrl(url, out var uri)) return null;

        var thresholds = ParseLenient(env(ThresholdsVar)) ?? Normalize(file.Thresholds) ?? DefaultThresholds;
        return new WebhookConfig(uri, key, thresholds);
    }

    public static bool IsWebUrl(string text, out Uri uri)
    {
        var ok = Uri.TryCreate(text, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https";
        uri = ok ? parsed! : null!;
        return ok;
    }

    private static string? Pick(string? fromEnv, string? fromFile) =>
        !string.IsNullOrWhiteSpace(fromEnv) ? fromEnv.Trim()
        : !string.IsNullOrWhiteSpace(fromFile) ? fromFile.Trim()
        : null;

    /// <summary>"80,100" to [80, 100], skipping anything that is not a number. Null when nothing valid is left.</summary>
    private static IReadOnlyList<int>? ParseLenient(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var values = new List<int>();
        foreach (var part in Split(text))
        {
            if (int.TryParse(part, out var n)) values.Add(n);
        }
        return Normalize(values);
    }

    /// <summary>For the settings page: every entry must be a number in range, or the whole text is rejected (null).</summary>
    public static IReadOnlyList<int>? ParseStrict(string text)
    {
        var values = new List<int>();
        foreach (var part in Split(text))
        {
            if (!int.TryParse(part, out var n) || n is < 1 or > MaxThreshold) return null;
            values.Add(n);
        }
        return Normalize(values);
    }

    public const int MaxThreshold = 1000;

    private static string[] Split(string text) =>
        text.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Drops values outside 1..1000 (a pace ring can pass 100), sorts, de-duplicates.</summary>
    private static IReadOnlyList<int>? Normalize(IEnumerable<int>? values)
    {
        var clean = values?.Where(v => v is >= 1 and <= MaxThreshold).Distinct().Order().ToArray();
        return clean is { Length: > 0 } ? clean : null;
    }
}

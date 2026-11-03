using System.IO;
using System.Text.Json;
using UsagePill.Settings;

namespace UsagePill.Webhook;

/// <summary>
/// Where to push, and at which usage percentages. Null from <see cref="Load"/> means the
/// feature is off: no URL or no key. Neither value is ever logged or echoed.
/// </summary>
public sealed record WebhookConfig(Uri Url, string Key, IReadOnlyList<int> Thresholds)
{
    public static readonly IReadOnlyList<int> DefaultThresholds = new[] { 80, 100 };

    public const string UrlVar = "USAGE_PILL_WEBHOOK_URL";
    public const string KeyVar = "USAGE_PILL_WEBHOOK_KEY";
    public const string ThresholdsVar = "USAGE_PILL_WEBHOOK_THRESHOLDS";

    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "usage-pill",
        "webhook.json");

    /// <summary>Env vars win over the file, field by field. A missing or damaged file is just "not set".</summary>
    public static WebhookConfig? Load(string path, Func<string, string?> env)
    {
        var file = ReadFile(path);

        var url = Pick(env(UrlVar), file?.Url);
        var key = Pick(env(KeyVar), file?.Key);
        if (url is null || key is null) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;

        var thresholds = ParseThresholds(env(ThresholdsVar)) ?? Normalize(file?.Thresholds) ?? DefaultThresholds;
        return new WebhookConfig(uri, key, thresholds);
    }

    private static string? Pick(string? fromEnv, string? fromFile) =>
        !string.IsNullOrWhiteSpace(fromEnv) ? fromEnv.Trim()
        : !string.IsNullOrWhiteSpace(fromFile) ? fromFile.Trim()
        : null;

    /// <summary>"80,100" to [80, 100]. Null when nothing valid is left, so the caller falls back.</summary>
    private static IReadOnlyList<int>? ParseThresholds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var values = new List<int>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out var n)) values.Add(n);
        }
        return Normalize(values);
    }

    /// <summary>Drops values outside 1..1000 (a pace ring can pass 100), sorts, de-duplicates.</summary>
    private static IReadOnlyList<int>? Normalize(IEnumerable<int>? values)
    {
        var clean = values?.Where(v => v is >= 1 and <= 1000).Distinct().Order().ToArray();
        return clean is { Length: > 0 } ? clean : null;
    }

    private static FileShape? ReadFile(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed record FileShape(string? Url, string? Key, int[]? Thresholds);
}

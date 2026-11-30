using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using UsagePill.Webhook;

namespace UsagePill.Tests;

public class WebhookSettingsTests : IDisposable
{
    private const string DummyKey = "dummy-key-123";
    private const string OtherKey = "other-key-456";

    private readonly string _dir = Directory.CreateTempSubdirectory("usagepill").FullName;
    private string ConfigPath => Path.Combine(_dir, "webhook.json");
    private string StatePath => Path.Combine(_dir, "webhook-state.json");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Stub(HttpStatusCode status) : HttpMessageHandler
    {
        public List<(Uri? Url, string Auth, string Body)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.RequestUri, request.Headers.Authorization!.ToString(), await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status);
        }
    }

    private (WebhookSettingsService Service, WebhookNotifier Notifier, Stub Http) Build(
        HttpStatusCode status = HttpStatusCode.OK, Dictionary<string, string>? env = null)
    {
        env ??= new();
        var stub = new Stub(status);
        var state = new WebhookStateStore(StatePath);
        var client = new WebhookClient(new HttpClient(stub), (_, _) => Task.CompletedTask, _ => { });
        Func<string, string?> lookup = k => env.GetValueOrDefault(k);
        var notifier = new WebhookNotifier(WebhookConfig.Load(ConfigPath, lookup), state, client, TimeProvider.System, TimeZoneInfo.Utc);
        return (new WebhookSettingsService(ConfigPath, state, notifier, lookup), notifier, stub);
    }

    private void WriteFile(string json) => File.WriteAllText(ConfigPath, json);

    [Fact]
    public void ACurrentFileWithoutEnabledStillLoadsAsOnWithDefaultThresholds()
    {
        WriteFile($$"""{ "url": "https://example.invalid/hook", "key": "{{DummyKey}}" }""");

        var view = Build().Service.Read();

        Assert.True(view.Enabled);
        Assert.True(view.KeySet);
        Assert.Equal("https://example.invalid/hook", view.Url);
        Assert.Equal("80, 100", view.Thresholds);
        Assert.True(view.Active);
    }

    [Fact]
    public void TheViewNeverCarriesTheStoredKey()
    {
        WriteFile($$"""{ "url": "https://example.invalid/hook", "key": "{{DummyKey}}" }""");

        var json = JsonSerializer.Serialize(Build().Service.Read());

        Assert.DoesNotContain(DummyKey, json);
    }

    [Fact]
    public void SavingWithABlankKeyKeepsTheStoredKeyAndANewKeyReplacesIt()
    {
        WriteFile($$"""{ "url": "https://example.invalid/hook", "key": "{{DummyKey}}" }""");
        var (service, _, _) = Build();

        Assert.Null(service.Save(new WebhookEdit("https://example.invalid/hook", "", "80, 100", true)));
        Assert.Equal(DummyKey, new WebhookConfigStore(ConfigPath).Load().Key);

        Assert.Null(service.Save(new WebhookEdit("https://example.invalid/hook", OtherKey, "80, 100", true)));
        Assert.Equal(OtherKey, new WebhookConfigStore(ConfigPath).Load().Key);
    }

    [Fact]
    public void SaveWritesTheSameSchemaTheLoaderAlreadyReads()
    {
        var (service, _, _) = Build();

        service.Save(new WebhookEdit("https://example.invalid/new", DummyKey, "50, 90 ,90", false));

        using var doc = JsonDocument.Parse(File.ReadAllText(ConfigPath));
        var root = doc.RootElement;
        Assert.Equal("https://example.invalid/new", root.GetProperty("url").GetString());
        Assert.Equal(DummyKey, root.GetProperty("key").GetString());
        Assert.Equal(new[] { 50, 90 }, root.GetProperty("thresholds").EnumerateArray().Select(e => e.GetInt32()));
        Assert.False(root.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void DisablingTurnsTheLivePillOffAndReEnablingTurnsItBackOn()
    {
        WriteFile($$"""{ "url": "https://example.invalid/hook", "key": "{{DummyKey}}" }""");
        var (service, notifier, _) = Build();
        Assert.True(notifier.Enabled);

        service.Save(new WebhookEdit("https://example.invalid/hook", null, "80, 100", false));
        Assert.False(notifier.Enabled);
        Assert.False(service.Read().Active);

        service.Save(new WebhookEdit("https://example.invalid/hook", null, "80, 100", true));
        Assert.True(notifier.Enabled);
    }

    [Fact]
    public void DisabledInTheFileBeatsEnvVars()
    {
        WriteFile("""{ "enabled": false }""");
        var env = new Dictionary<string, string>
        {
            [WebhookConfig.UrlVar] = "https://example.invalid/hook",
            [WebhookConfig.KeyVar] = DummyKey,
        };

        Assert.Null(WebhookConfig.Load(ConfigPath, k => env.GetValueOrDefault(k)));
    }

    [Fact]
    public void TheViewFlagsWhichFieldsTheEnvironmentOverrides()
    {
        var env = new Dictionary<string, string> { [WebhookConfig.KeyVar] = DummyKey };

        var view = Build(env: env).Service.Read();

        Assert.True(view.KeyFromEnv);
        Assert.False(view.UrlFromEnv);
        Assert.DoesNotContain(DummyKey, JsonSerializer.Serialize(view));
    }

    [Theory]
    [InlineData("ftp://example.invalid/x", "80", "URL must start with")]
    [InlineData("not a url", "80", "URL must start with")]
    [InlineData("https://example.invalid/x", "80, abc", "Thresholds")]
    [InlineData("https://example.invalid/x", "0", "Thresholds")]
    [InlineData("https://example.invalid/x", "5000", "Thresholds")]
    public void InvalidFormsAreRejectedAndNothingIsWritten(string url, string thresholds, string expected)
    {
        var (service, _, _) = Build();

        var error = service.Save(new WebhookEdit(url, DummyKey, thresholds, true));

        Assert.Contains(expected, error);
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public void EmptyThresholdsFallBackToTheDefaults()
    {
        var (service, _, _) = Build();
        service.Save(new WebhookEdit("https://example.invalid/hook", DummyKey, "  ", true));

        Assert.Equal("80, 100", service.Read().Thresholds);
        Assert.Equal(new[] { 80, 100 }, WebhookConfig.Load(ConfigPath, _ => null)!.Thresholds);
    }

    [Fact]
    public async Task SendTestUsesTheFormValuesAndReportsTheStatusCodeWithoutSaving()
    {
        var (service, _, http) = Build(HttpStatusCode.Accepted);

        var result = await service.TestAsync(new WebhookEdit("https://example.invalid/typed", OtherKey, "80", true), 42);

        Assert.True(result.Ok);
        Assert.Equal(202, result.Status);
        Assert.Equal("HTTP 202", WebhookSettingsService.DescribeResult(result));
        var call = Assert.Single(http.Calls);
        Assert.Equal("https://example.invalid/typed", call.Url!.ToString());
        Assert.Equal("Bearer " + OtherKey, call.Auth);
        using var body = JsonDocument.Parse(call.Body);
        Assert.Equal(0, body.RootElement.GetProperty("threshold").GetInt32());
        Assert.True(body.RootElement.GetProperty("test").GetBoolean());
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public async Task SendTestFallsBackToTheStoredKeyWhenNoneIsTyped()
    {
        WriteFile($$"""{ "url": "https://example.invalid/hook", "key": "{{DummyKey}}" }""");
        var (service, _, http) = Build();

        await service.TestAsync(new WebhookEdit("https://example.invalid/hook", "", "80, 100", true), null);

        Assert.Equal("Bearer " + DummyKey, Assert.Single(http.Calls).Auth);
    }

    [Fact]
    public async Task SendTestWithoutAKeyOrUrlMakesNoRequest()
    {
        var (service, _, http) = Build();

        var noKey = await service.TestAsync(new WebhookEdit("https://example.invalid/hook", "", "80", true), null);
        var noUrl = await service.TestAsync(new WebhookEdit("", DummyKey, "80", true), null);

        Assert.False(noKey.Ok);
        Assert.False(noUrl.Ok);
        Assert.Empty(http.Calls);
    }

    [Fact]
    public async Task AFailedTestShowsTheStatusCode()
    {
        var (service, _, _) = Build(HttpStatusCode.Forbidden);

        var result = await service.TestAsync(new WebhookEdit("https://example.invalid/hook", DummyKey, "80", true), null);

        Assert.False(result.Ok);
        Assert.Equal(403, result.Status);
        Assert.Equal("failed, HTTP 403", WebhookSettingsService.DescribeResult(result));
    }

    [Fact]
    public async Task TheLastSentResultIsRememberedAcrossRestarts()
    {
        var (service, _, _) = Build(HttpStatusCode.OK);
        await service.TestAsync(new WebhookEdit("https://example.invalid/hook", DummyKey, "80", true), 12);

        var reloaded = Build().Service.Read().Last;

        Assert.NotNull(reloaded);
        Assert.True(reloaded.Ok);
        Assert.True(reloaded.Test);
        Assert.Equal(200, reloaded.Status);
        Assert.Contains("test, HTTP 200", WebhookSettingsService.DescribeLast(reloaded));
        Assert.DoesNotContain(DummyKey, File.ReadAllText(StatePath));
    }

    [Fact]
    public async Task ARealCrossingRecordsItsThresholdAsTheLastSent()
    {
        WriteFile($$"""{ "url": "https://example.invalid/hook", "key": "{{DummyKey}}" }""");
        var (service, notifier, _) = Build();

        await notifier.Observe(85)!;

        var last = service.Read().Last!;
        Assert.False(last.Test);
        Assert.Equal(80, last.Threshold);
        Assert.Contains("threshold 80, HTTP 200", WebhookSettingsService.DescribeLast(last));
    }

    [Fact]
    public void StateFilesFromBeforeLastSentExistedStillLoad()
    {
        File.WriteAllText(StatePath, """{ "day": "2026-11-03", "fired": [80] }""");

        var state = new WebhookStateStore(StatePath).Load();

        Assert.Equal(new[] { 80 }, state.Fired);
        Assert.Null(state.LastSent);
    }
}

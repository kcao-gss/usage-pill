using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using UsagePill.Core;
using UsagePill.Pacing;
using UsagePill.Ui;
using UsagePill.Webhook;

namespace UsagePill.Tests;

public class WebhookTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("usagepill").FullName;
    private string StatePath => Path.Combine(_dir, "webhook-state.json");

    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static DateTimeOffset At(int day, int hour = 12) => new(2026, 11, day, hour, 0, 0, TimeSpan.Zero);

    private WebhookTracker Tracker(params int[] thresholds) =>
        new(thresholds, new WebhookStateStore(StatePath), Utc);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void FiresEachThresholdWhenFirstCrossed()
    {
        var t = Tracker(80, 100);
        Assert.Empty(t.Crossed(79, At(3)));
        Assert.Equal(new[] { 80 }, t.Crossed(80, At(3)));
        Assert.Equal(new[] { 100 }, t.Crossed(100, At(3)));
    }

    [Fact]
    public void AJumpPastSeveralThresholdsFiresAllOfThem()
    {
        Assert.Equal(new[] { 80, 100 }, Tracker(100, 80).Crossed(100, At(3)));
    }

    [Fact]
    public void FiresOncePerThresholdPerDayEvenAfterDippingBelow()
    {
        var t = Tracker(80, 100);
        Assert.Equal(new[] { 80 }, t.Crossed(85, At(3)));
        Assert.Empty(t.Crossed(85, At(3, 13)));
        Assert.Empty(t.Crossed(40, At(3, 14)));
        Assert.Empty(t.Crossed(90, At(3, 15)));
    }

    [Fact]
    public void FiredStateSurvivesARestart()
    {
        Tracker(80, 100).Crossed(85, At(3));

        var restarted = Tracker(80, 100);
        Assert.Empty(restarted.Crossed(85, At(3, 18)));
        Assert.Equal(new[] { 100 }, restarted.Crossed(100, At(3, 19)));
    }

    [Fact]
    public void ANewLocalDayFiresAgain()
    {
        var t = Tracker(80, 100);
        t.Crossed(100, At(3, 23));
        Assert.Equal(new[] { 80, 100 }, t.Crossed(100, At(4, 0)));
    }

    [Fact]
    public void DayRolloverFollowsTheLocalZoneNotUtc()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(-6), "t", "t");
        var t = new WebhookTracker(new[] { 80 }, new WebhookStateStore(StatePath), zone);

        // 03:00 UTC on the 4th is 21:00 on the 3rd locally; 07:00 UTC is 01:00 on the 4th.
        Assert.Equal(new[] { 80 }, t.Crossed(90, new DateTimeOffset(2026, 11, 4, 3, 0, 0, TimeSpan.Zero)));
        Assert.Empty(t.Crossed(90, new DateTimeOffset(2026, 11, 4, 5, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new[] { 80 }, t.Crossed(90, new DateTimeOffset(2026, 11, 4, 7, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void ADamagedStateFileStartsClean()
    {
        File.WriteAllText(StatePath, "{ not json");
        Assert.Equal(new[] { 80 }, Tracker(80).Crossed(80, At(3)));
    }

    // --- client ---

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(string Auth, string Body)> Calls { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Headers.Authorization!.ToString(), await request.Content!.ReadAsStringAsync(ct)));
            return await respond(request);
        }
    }

    private static readonly WebhookConfig Config = new(new Uri("https://example.test/hook"), "k3y", new[] { 80, 100 });

    private static (WebhookClient Client, List<TimeSpan> Delays, List<string> Logs) ClientFor(StubHandler handler)
    {
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var client = new WebhookClient(new HttpClient(handler), (d, _) => { delays.Add(d); return Task.CompletedTask; }, logs.Add);
        return (client, delays, logs);
    }

    [Fact]
    public async Task PostsJsonWithBearerKey()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var (client, _, _) = ClientFor(handler);

        var result = await client.PostAsync(Config, new WebhookPayload(83, 80, "2026-11-03T11:48:00-06:00"));

        Assert.True(result.Ok);
        var call = Assert.Single(handler.Calls);
        Assert.Equal("Bearer k3y", call.Auth);
        using var doc = JsonDocument.Parse(call.Body);
        var root = doc.RootElement;
        Assert.Equal(83, root.GetProperty("usage_percent").GetDouble());
        Assert.Equal(80, root.GetProperty("threshold").GetInt32());
        Assert.Equal("2026-11-03T11:48:00-06:00", root.GetProperty("timestamp").GetString());
        Assert.Equal("usage-pill", root.GetProperty("source").GetString());
        Assert.False(root.TryGetProperty("test", out _));
    }

    [Fact]
    public async Task RetriesNetworkErrorsWithBackoffThenSucceeds()
    {
        var n = 0;
        var handler = new StubHandler(_ => ++n < 3
            ? throw new HttpRequestException("boom https://example.test/hook")
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var (client, delays, logs) = ClientFor(handler);

        var result = await client.PostAsync(Config, new WebhookPayload(90, 80, "t"));

        Assert.True(result.Ok);
        Assert.Equal(3, handler.Calls.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) }, delays);
        Assert.Empty(logs);
    }

    [Fact]
    public async Task GivesUpAfterThreeTriesAndLogsNoUrlOrKey()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("boom https://example.test/hook k3y"));
        var (client, _, logs) = ClientFor(handler);

        var result = await client.PostAsync(Config, new WebhookPayload(90, 80, "t"));

        Assert.False(result.Ok);
        Assert.Equal(3, handler.Calls.Count);
        Assert.Equal("webhook post failed: HttpRequestException", Assert.Single(logs));
    }

    [Fact]
    public async Task ServerErrorsRetryButClientErrorsDoNot()
    {
        var server = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)));
        var (c1, _, l1) = ClientFor(server);
        await c1.PostAsync(Config, new WebhookPayload(90, 80, "t"));
        Assert.Equal(3, server.Calls.Count);
        Assert.Equal("webhook post failed: 502", Assert.Single(l1));

        var client = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var (c2, _, l2) = ClientFor(client);
        await c2.PostAsync(Config, new WebhookPayload(90, 80, "t"));
        Assert.Single(client.Calls);
        Assert.Equal("webhook post failed: 401", Assert.Single(l2));
    }

    // --- notifier ---

    [Fact]
    public async Task NotifierPostsOnceForACrossingAndTestSendIsMarked()
    {
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var (client, _, _) = ClientFor(handler);
        var notifier = new WebhookNotifier(Config, new WebhookStateStore(StatePath), client, TimeProvider.System, Utc);

        Assert.Null(notifier.Observe(10));
        await notifier.Observe(85)!;
        Assert.Null(notifier.Observe(86));
        Assert.Single(handler.Calls);

        await notifier.SendTestAsync(86);
        using var doc = JsonDocument.Parse(handler.Calls[1].Body);
        Assert.Equal(0, doc.RootElement.GetProperty("threshold").GetInt32());
        Assert.True(doc.RootElement.GetProperty("test").GetBoolean());
    }

    // --- weekly ---

    private static readonly WeekDays Week1 = new(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 8));
    private static readonly WeekDays Week2 = new(new DateOnly(2026, 11, 9), new DateOnly(2026, 11, 15));

    [Fact]
    public void WeeklyFiresAtFiftyEightyAndHundredOncePerWeekWhateverTheDailyThresholdsAre()
    {
        // The daily thresholds here are just 90; the weekly ones are fixed.
        var t = Tracker(90);
        Assert.Empty(t.CrossedWeekly(49, Week1));
        Assert.Equal(new[] { 50 }, t.CrossedWeekly(50, Week1));
        Assert.Equal(new[] { 80 }, t.CrossedWeekly(85, Week1));
        Assert.Empty(t.CrossedWeekly(85, Week1));
        Assert.Empty(t.CrossedWeekly(10, Week1));
        Assert.Equal(new[] { 100 }, t.CrossedWeekly(120, Week1));
        Assert.Empty(t.CrossedWeekly(120, Week1));
    }

    [Fact]
    public void AJumpPastSeveralWeeklyThresholdsFiresAllOfThem()
    {
        Assert.Equal(new[] { 50, 80, 100 }, Tracker(90).CrossedWeekly(130, Week1));
    }

    [Fact]
    public void TheNextMondayRearmsEveryWeeklyThreshold()
    {
        var t = Tracker(90);
        Assert.Equal(new[] { 50, 80, 100 }, t.CrossedWeekly(130, Week1));

        Assert.Equal(new[] { 50 }, t.CrossedWeekly(55, Week2));
        Assert.Empty(t.CrossedWeekly(55, Week2));
    }

    [Fact]
    public void WeeklyFiredStateSurvivesARestart()
    {
        Tracker(90).CrossedWeekly(85, Week1);

        var restarted = Tracker(90);
        Assert.Empty(restarted.CrossedWeekly(85, Week1));
        Assert.Equal(new[] { 100 }, restarted.CrossedWeekly(100, Week1));
    }

    [Fact]
    public void DailyAndWeeklyStateDoNotResetEachOther()
    {
        var t = Tracker(80);
        Assert.Equal(new[] { 80 }, t.Crossed(90, At(3)));
        Assert.Equal(new[] { 50, 80 }, t.CrossedWeekly(90, Week1));

        // A new day re-arms the daily threshold but not the week's.
        Assert.Equal(new[] { 80 }, t.Crossed(90, At(4)));
        Assert.Empty(t.CrossedWeekly(90, Week1));

        // A new week re-arms the weekly thresholds but not the day's.
        Assert.Equal(new[] { 50, 80 }, t.CrossedWeekly(90, Week2));
        Assert.Empty(t.Crossed(90, At(4, 13)));
    }

    [Fact]
    public void AStateFileFromBeforeTheWeeklyWindowStillLoads()
    {
        File.WriteAllText(StatePath, """
            { "day": "2026-11-03", "fired": [80], "lastSent": { "at": "2026-11-03T11:48:00-06:00", "threshold": 80, "ok": true, "status": 200, "error": null, "test": false } }
            """);
        var store = new WebhookStateStore(StatePath);

        Assert.Equal("daily", store.Load().LastSent!.Window);
        Assert.Empty(store.WeeklyFiredIn(Week1));
        Assert.Equal(new[] { 80 }, store.FiredOn(At(3), Utc));
        Assert.Equal(new[] { 50 }, new WebhookTracker(new[] { 80 }, store, Utc).CrossedWeekly(55, Week1));
        Assert.Equal(new[] { 80 }, store.Load().Fired);
    }

    private static readonly WeekDays Nov23To30 = new(new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 30));

    [Theory]
    [InlineData("2026-11-23")] // the ring's own key
    [InlineData("2026-11-30")] // the earlier build's calendar Monday, inside the merged week
    [InlineData("2026-11-26")] // any day inside the week
    public void AWeekKeyInsideTheRingWeekKeepsItsFiredList(string storedKey)
    {
        File.WriteAllText(StatePath, $$"""{ "day": "", "fired": [], "week": "{{storedKey}}", "weeklyFired": [50, 80] }""");
        var store = new WebhookStateStore(StatePath);

        Assert.Equal(new[] { 50, 80 }, store.WeeklyFiredIn(Nov23To30));
        var t = new WebhookTracker(new[] { 90 }, store, Utc);
        Assert.Empty(t.CrossedWeekly(81, Nov23To30));
        Assert.Equal("2026-11-23", store.Load().Week);
        Assert.Equal(new[] { 100 }, t.CrossedWeekly(100, Nov23To30));
    }

    [Theory]
    [InlineData("2026-11-22")] // the day before the week
    [InlineData("2026-12-01")] // the day after it
    [InlineData("")]
    [InlineData("week of the 23rd")]
    [InlineData("2026-13-45")]
    public void AWeekKeyOutsideTheRingWeekOrNotADateIsAnotherWeekAndRearms(string storedKey)
    {
        File.WriteAllText(StatePath, $$"""{ "day": "", "fired": [], "week": "{{storedKey}}", "weeklyFired": [50, 80, 100] }""");
        var store = new WebhookStateStore(StatePath);

        Assert.Empty(store.WeeklyFiredIn(Nov23To30));
        Assert.Equal(new[] { 50, 80 }, new WebhookTracker(new[] { 90 }, store, Utc).CrossedWeekly(81, Nov23To30));
    }

    private static readonly TimeZoneInfo Central = TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time");

    private static DateTimeOffset Cst(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, TimeSpan.FromHours(-6));

    /// <summary>Feeds readings into a ledger the way SpendTracker does, then computes the spend budget at the last one.</summary>
    private static SpendBudget Budget(params (DateTimeOffset At, decimal Used)[] readings)
    {
        var ledger = SpendLedger.Empty;
        SpendMonth month = null!;
        var today = 0;
        foreach (var (at, used) in readings)
        {
            month = SpendMonth.Containing(at, Central);
            today = month.IndexOf(at);
            ledger = ledger.Record(new SpendInfo(used, 1000m, "USD", Severity.Normal), month.Span.Start, month.Days[today].Date);
        }
        return SpendBudget.Compute(new SpendInfo(readings[^1].Used, 1000m, "USD", Severity.Normal), ledger, month, today);
    }

    /// <summary>Thursday Nov 26 12:24 CT, the reading that sent the false weekly 100: $469.70 when the week began, $234.19 spent since.</summary>
    private static SpendBudget IncidentBudget() => Budget(
        (Cst(11, 22, 22), 469.70m), (Cst(11, 25, 22), 688.37m), (Cst(11, 26, 12, 24), 703.89m));

    private WebhookNotifier Notifier(StubHandler handler, string? statePath = null)
    {
        var (client, _, _) = ClientFor(handler);
        return new WebhookNotifier(Config, new WebhookStateStore(statePath ?? StatePath), client, TimeProvider.System, Utc);
    }

    private static JsonElement[] Posted(StubHandler handler) => handler.Calls.Select(c => JsonDocument.Parse(c.Body).RootElement.Clone()).ToArray();

    [Fact]
    public void TheWeekThatSentAFalseHundredReadsFortyFourOnTheRingAndFiresNothingWeekly()
    {
        var budget = IncidentBudget();

        // The ring's own figures: $234.19 of $530.30, and the webhook reads that same number.
        Assert.Equal(234.19m, budget.Week.Spent);
        Assert.Equal(530.30m, Math.Round(budget.Week.Share, 2));
        Assert.Equal(44, LimitDisplay.WeekPercent(budget));

        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var notifier = Notifier(handler);
        var daily = (int)Math.Floor(budget.Today.Percent);

        Assert.Null(notifier.Observe(daily, budget));
        Assert.Empty(handler.Calls);
    }

    private const string CalendarKeyState = """
        { "day": "2026-11-30", "fired": [], "week": "2026-11-30", "weeklyFired": [50, 80] }
        """;

    /// <summary>Mon Nov 30 09:25 CT: the first Monday-calendar key meets the ring's merged Nov 23-30 week at 81%.</summary>
    private static SpendBudget MergedWeekAt81() => Budget((Cst(11, 22, 22), 469.70m), (Cst(11, 30, 9, 25), 899.90m));

    [Fact]
    public void TheMergedWeekIsNov23ToNov30AndReadsEightyOne()
    {
        var budget = MergedWeekAt81();
        Assert.Equal(new WeekDays(new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 30)), new WeekDays(budget.WeekFirstDay, budget.WeekLastDay));
        Assert.Equal(430.20m, budget.Week.Spent);
        Assert.Equal(530.30m, Math.Round(budget.Week.Share, 2));
        Assert.Equal(81, LimitDisplay.WeekPercent(budget));
    }

    [Fact]
    public void AnUpgradeFromTheCalendarMondayKeyFiresNothingAlreadySent()
    {
        // weekly.1 rolled its state to the calendar Monday (2026-11-30) at midnight; weekly.2 names the
        // same week by the ring's first day (2026-11-23). Both 50 and 80 were already sent.
        File.WriteAllText(StatePath, CalendarKeyState);
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        Assert.Null(Notifier(handler).Observe(null, MergedWeekAt81()));

        Assert.Empty(handler.Calls);
        var state = new WebhookStateStore(StatePath).Load();
        Assert.Equal("2026-11-23", state.Week);
        Assert.Equal(new[] { 50, 80 }, state.WeeklyFired);
    }

    [Fact]
    public async Task AnUpgradeKeepsTheFiredListSoOnlyAGenuinelyNewCrossingFires()
    {
        File.WriteAllText(StatePath, """
            { "day": "2026-11-30", "fired": [], "week": "2026-11-30", "weeklyFired": [50] }
            """);
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        await Notifier(handler).Observe(null, MergedWeekAt81())!;

        // 50 was sent under the old key and is not repeated; 80 was not, and 81% has crossed it.
        Assert.Equal(new[] { 80 }, Posted(handler).Select(e => e.GetProperty("threshold").GetInt32()));
        Assert.Equal(new[] { 50, 80 }, new WebhookStateStore(StatePath).Load().WeeklyFired);
    }

    [Fact]
    public async Task AKeyFromAnEarlierWeekStillRearmsEverythingForTheNewWeek()
    {
        File.WriteAllText(StatePath, """
            { "day": "2026-11-30", "fired": [], "week": "2026-11-16", "weeklyFired": [50, 80, 100] }
            """);
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        await Notifier(handler).Observe(null, MergedWeekAt81())!;

        Assert.Equal(new[] { 50, 80 }, Posted(handler).Select(e => e.GetProperty("threshold").GetInt32()));
    }

    [Fact]
    public async Task ARealWeeklyCrossingFiresOnceWithTheSpentAndLimitBehindThePercent()
    {
        // Week of Mon Nov 9: $150 used when it began, $430 by Wednesday noon, over the week's share.
        var budget = Budget((Cst(11, 8, 22), 150m), (Cst(11, 11, 12), 430m));
        Assert.True(budget.Week.Percent >= 100);

        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var notifier = Notifier(handler);

        await notifier.Observe(null, budget)!;

        var weekly = Posted(handler);
        Assert.Equal(new[] { 50, 80, 100 }, weekly.Select(e => e.GetProperty("threshold").GetInt32()));
        Assert.All(weekly, e => Assert.Equal("weekly", e.GetProperty("window").GetString()));
        var last = weekly[^1];
        Assert.Equal(LimitDisplay.WeekPercent(budget), last.GetProperty("usage_percent").GetInt32());
        Assert.Equal(280m, last.GetProperty("spent").GetDecimal());
        Assert.Equal(Math.Round(budget.Week.Share, 2), last.GetProperty("limit").GetDecimal());
        Assert.Equal("USD", last.GetProperty("currency").GetString());

        // Each fires once for the week, however many readings follow.
        Assert.Null(notifier.Observe(null, budget));
        Assert.Null(notifier.Observe(null, budget));
    }

    [Fact]
    public async Task ADailyPushCarriesTodaysSpentAndShareAndASessionPushCarriesNoMoney()
    {
        var budget = Budget((Cst(11, 8, 22), 150m), (Cst(11, 9, 12), 190m));
        var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        var notifier = Notifier(handler);

        await notifier.Observe(85, budget)!;

        var daily = Posted(handler).Single(e => e.GetProperty("window").GetString() == "daily");
        Assert.Equal(80, daily.GetProperty("threshold").GetInt32());
        Assert.Equal(40m, daily.GetProperty("spent").GetDecimal());
        Assert.Equal(Math.Round(budget.Today.Share, 2), daily.GetProperty("limit").GetDecimal());

        // A session account has a percent of a limit, not of money: no spent, limit or currency.
        var sessionHandler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
        await Notifier(sessionHandler, Path.Combine(_dir, "session-state.json")).Observe(85)!;
        var session = Assert.Single(Posted(sessionHandler));
        Assert.False(session.TryGetProperty("spent", out _));
        Assert.False(session.TryGetProperty("limit", out _));
        Assert.False(session.TryGetProperty("currency", out _));
    }

    // --- config ---

    private string ConfigPath => Path.Combine(_dir, "webhook.json");

    [Fact]
    public void WithoutUrlAndKeyTheFeatureIsOff()
    {
        Assert.Null(WebhookConfig.Load(ConfigPath, _ => null));
        File.WriteAllText(ConfigPath, """{ "url": "https://example.test/h" }""");
        Assert.Null(WebhookConfig.Load(ConfigPath, _ => null));
    }

    [Fact]
    public void FileSuppliesValuesAndDefaultsThresholds()
    {
        File.WriteAllText(ConfigPath, """{ "url": "https://example.test/h", "key": "abc" }""");
        var config = WebhookConfig.Load(ConfigPath, _ => null)!;
        Assert.Equal("abc", config.Key);
        Assert.Equal(new[] { 80, 100 }, config.Thresholds);
    }

    [Fact]
    public void EnvVarsOverrideTheFile()
    {
        File.WriteAllText(ConfigPath, """{ "url": "https://file.test/h", "key": "abc", "thresholds": [50] }""");
        var env = new Dictionary<string, string>
        {
            [WebhookConfig.UrlVar] = "https://env.test/h",
            [WebhookConfig.ThresholdsVar] = "90, 60,60,bogus",
        };
        var config = WebhookConfig.Load(ConfigPath, k => env.GetValueOrDefault(k))!;
        Assert.Equal("env.test", config.Url.Host);
        Assert.Equal("abc", config.Key);
        Assert.Equal(new[] { 60, 90 }, config.Thresholds);
    }

    [Fact]
    public void ANonHttpUrlTurnsTheFeatureOff()
    {
        File.WriteAllText(ConfigPath, """{ "url": "ftp://example.test/h", "key": "abc" }""");
        Assert.Null(WebhookConfig.Load(ConfigPath, _ => null));
    }
}

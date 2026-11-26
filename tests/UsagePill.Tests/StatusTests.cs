using System.IO;
using System.Text.Json;
using UsagePill.Core;
using UsagePill.Pacing;
using UsagePill.Status;
using UsagePill.Webhook;

namespace UsagePill.Tests;

public class StatusTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("usagepill").FullName;
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.Utc;
    private static readonly DateTimeOffset Now = new(2026, 11, 3, 18, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Resets = new(2026, 11, 3, 21, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static UsageSnapshot Session(double percent) => new(
        new[] { new UsageLimit(LimitKind.Session, percent, Severity.Normal, Resets, null) }, null, Now);

    private static UsageSnapshot SpendOnly(decimal used, decimal limit) => new(
        Array.Empty<UsageLimit>(), new SpendInfo(used, limit, "USD", Severity.Normal), Now);

    private StatusService Service(
        Func<CancellationToken, Task<UsageSnapshot>> fetch,
        IReadOnlyList<int>? thresholds = null,
        TimeSpan? ttl = null,
        TimeProvider? time = null) => new(
            fetch,
            new SpendLedgerStore(Path.Combine(_dir, "spend-ledger.json")),
            new WebhookStateStore(Path.Combine(_dir, "webhook-state.json")),
            () => thresholds ?? WebhookConfig.DefaultThresholds,
            new StatusCache(Path.Combine(_dir, "status-cache.json"), ttl ?? StatusCache.DefaultTtl),
            time ?? new FixedTime(Now),
            Zone);

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(79, 0)]
    [InlineData(80, 1)]
    [InlineData(99, 1)]
    [InlineData(100, 2)]
    [InlineData(150, 2)]
    public async Task ExitCodeFollowsTheEightyAndHundredBands(double percent, int expected)
    {
        var report = await Service(_ => Task.FromResult(Session(percent))).RunAsync(fresh: true, default);

        Assert.Equal(expected, report.ExitCode);
    }

    [Fact]
    public async Task TheHeadlineIsTheNumberTheTrayShowsFlooredToAWholePercent()
    {
        var report = await Service(_ => Task.FromResult(Session(79.9))).RunAsync(true, default);

        Assert.Equal(79, report.Data!.Percent);
        Assert.Equal(0, report.ExitCode);
        Assert.Equal(StatusData.SessionKind, report.Data.Kind);
        Assert.Equal(Resets, report.Data.ResetsAt);
    }

    [Fact]
    public async Task ASpendOnlyAccountGetsTheRingsWeekBlockInTheStatusZone()
    {
        var report = await Service(_ => Task.FromResult(SpendOnly(30m, 100m))).RunAsync(true, default);

        // Nov 1 is a lone Sunday, so it joins the week of Nov 2: eight days of a $100 cap over 30 days,
        // $26.67. The first reading lands on Nov 3 and the month opened at 0, so all $30 counts as spent.
        var weekly = report.Data!.Weekly!;
        Assert.Equal(26.67m, weekly.Limit);
        Assert.Equal(30m, weekly.Used);
        Assert.Equal(112, weekly.Percent);
        Assert.Equal(StatusSource.Derived, weekly.Source);

        using var json = JsonDocument.Parse(report.ToJson(Zone));
        var block = json.RootElement.GetProperty("weekly");
        Assert.Equal("2026-11-01T00:00:00+00:00", block.GetProperty("week_start").GetString());
        Assert.Equal("2026-11-08T23:59:00+00:00", block.GetProperty("week_end").GetString());
        Assert.Equal("2026-11-09T00:00:00+00:00", block.GetProperty("resets_at").GetString());
        Assert.Equal("derived", block.GetProperty("source").GetString());
        Assert.False(block.TryGetProperty("carried_over", out _));
    }

    [Fact]
    public async Task EveryNumberIsLabelledEndpointOrDerived()
    {
        var spendOnly = await Service(_ => Task.FromResult(SpendOnly(30m, 100m))).RunAsync(true, default);
        using var spend = JsonDocument.Parse(spendOnly.ToJson(Zone));
        var sources = spend.RootElement.GetProperty("sources");
        Assert.Equal("derived", sources.GetProperty("headline_percent").GetString());
        Assert.Equal("derived", sources.GetProperty("resets_at").GetString());
        Assert.Equal("derived", sources.GetProperty("spend").GetProperty("today").GetString());
        Assert.Equal("derived", sources.GetProperty("spend").GetProperty("today_share").GetString());
        Assert.Equal("endpoint", sources.GetProperty("spend").GetProperty("month_used").GetString());
        Assert.Equal("endpoint", sources.GetProperty("spend").GetProperty("month_limit").GetString());

        var session = await Service(_ => Task.FromResult(Session(40))).RunAsync(true, default);
        using var sessionJson = JsonDocument.Parse(session.ToJson(Zone));
        Assert.Equal("endpoint", sessionJson.RootElement.GetProperty("sources").GetProperty("headline_percent").GetString());
        Assert.Equal("endpoint", sessionJson.RootElement.GetProperty("sources").GetProperty("resets_at").GetString());
    }

    [Fact]
    public async Task ASessionAccountHasNoWeeklyBlock()
    {
        var report = await Service(_ => Task.FromResult(Session(40))).RunAsync(true, default);

        Assert.Null(report.Data!.Weekly);
        using var json = JsonDocument.Parse(report.ToJson(Zone));
        Assert.False(json.RootElement.TryGetProperty("weekly", out _));
    }

    [Fact]
    public async Task TheWeekBlockIsTheNumberTheRingShowsAndTheExitCodeStaysOnTheDailyHeadline()
    {
        // $30 went in on Nov 2 out of $100. The week's share is the whole $100 spread over 30 days for
        // 8 days: 26.67, so the week reads 112 as the ring does. Today spent nothing.
        var monthStart = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var ledger = SpendLedger.Empty
            .Record(new SpendInfo(0m, 100m, "USD", Severity.Normal), monthStart, new DateOnly(2026, 11, 1))
            .Record(new SpendInfo(30m, 100m, "USD", Severity.Normal), monthStart, new DateOnly(2026, 11, 2));
        new SpendLedgerStore(Path.Combine(_dir, "spend-ledger.json")).Save(ledger);

        var report = await Service(_ => Task.FromResult(SpendOnly(30m, 100m))).RunAsync(true, default);

        Assert.Equal(112, report.Data!.Weekly!.Percent);
        Assert.Equal(30m, report.Data.Weekly.Used);
        Assert.Equal(26.67m, report.Data.Weekly.Limit);
        Assert.Equal(0, report.Data.Percent);
        Assert.Equal(0, report.ExitCode);
    }

    [Fact]
    public async Task ASpendOnlyAccountReportsTodaysShareAndSpend()
    {
        var report = await Service(_ => Task.FromResult(SpendOnly(30m, 100m))).RunAsync(true, default);

        Assert.Equal(StatusData.SpendTodayKind, report.Data!.Kind);
        Assert.Equal(LimitDisplayPercent(SpendOnly(30m, 100m)), report.Data.Percent);
        Assert.NotNull(report.Data.Spend!.Today);
        Assert.Equal(30m, report.Data.Spend.MonthUsed);
        Assert.Equal(100m, report.Data.Spend.MonthLimit);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), report.Data.ResetsAt);
    }

    private static int LimitDisplayPercent(UsageSnapshot snapshot)
    {
        var budget = new SpendTracker(new SpendLedgerStore(Path.Combine(Path.GetTempPath(), "none-" + Guid.NewGuid() + ".json")), Zone, persist: false)
            .Update(new UsageState(UsageStatus.Ok, snapshot, null, null));
        return UsagePill.Ui.LimitDisplay.HeadlinePercent(snapshot, budget)!.Value;
    }

    [Fact]
    public async Task TheStatusCommandNeverWritesThePillsSpendLedger()
    {
        await Service(_ => Task.FromResult(SpendOnly(30m, 100m))).RunAsync(true, default);

        Assert.False(File.Exists(Path.Combine(_dir, "spend-ledger.json")));
    }

    [Fact]
    public async Task CrossedTodayCombinesTheCurrentReadingWithWhatTheWebhookAlreadyFired()
    {
        // Fired 80 and 100 earlier today, session has since dropped to 10%.
        new WebhookStateStore(Path.Combine(_dir, "webhook-state.json"))
            .Update(_ => new WebhookState("2026-11-03", new[] { 80, 100 }));

        var low = await Service(_ => Task.FromResult(Session(10))).RunAsync(true, default);
        Assert.Equal(new[] { 80, 100 }, low.CrossedToday);
        Assert.Equal(new[] { 80, 100 }, low.FiredToday);
        Assert.Equal(0, low.ExitCode);

        // With nothing fired, a reading of 85 counts as having crossed 80 only.
        var other = Path.Combine(_dir, "other");
        Directory.CreateDirectory(other);
        var fresh = new StatusService(
            _ => Task.FromResult(Session(85)),
            new SpendLedgerStore(Path.Combine(other, "l.json")),
            new WebhookStateStore(Path.Combine(other, "s.json")),
            () => WebhookConfig.DefaultThresholds,
            new StatusCache(Path.Combine(other, "c.json"), TimeSpan.Zero),
            new FixedTime(Now), Zone);
        var report = await fresh.RunAsync(true, default);
        Assert.Equal(new[] { 80 }, report.CrossedToday);
        Assert.Empty(report.FiredToday);
    }

    [Fact]
    public async Task AFiredListFromYesterdayDoesNotCountToday()
    {
        new WebhookStateStore(Path.Combine(_dir, "webhook-state.json"))
            .Update(_ => new WebhookState("2026-11-02", new[] { 80, 100 }));

        var report = await Service(_ => Task.FromResult(Session(10))).RunAsync(true, default);

        Assert.Empty(report.CrossedToday);
    }

    [Fact]
    public async Task CustomThresholdsAreReportedButExitCodesStayAtEightyAndHundred()
    {
        var report = await Service(_ => Task.FromResult(Session(55)), thresholds: new[] { 50, 90 }).RunAsync(true, default);

        Assert.Equal(new[] { 50, 90 }, report.Thresholds);
        Assert.Equal(new[] { 50 }, report.CrossedToday);
        Assert.Equal(0, report.ExitCode);
    }

    [Fact]
    public async Task JsonHasStableSnakeCaseFieldsAndNoSecretsOrUrls()
    {
        var report = await Service(_ => Task.FromResult(Session(85))).RunAsync(true, default);

        var json = report.ToJson(Zone);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(1, root.GetProperty("exit_code").GetInt32());
        Assert.Equal(85, root.GetProperty("headline_percent").GetInt32());
        Assert.Equal("session", root.GetProperty("headline_kind").GetString());
        Assert.Equal("2026-11-03T21:00:00+00:00", root.GetProperty("resets_at").GetString());
        Assert.Equal(new[] { 80, 100 }, root.GetProperty("thresholds").EnumerateArray().Select(e => e.GetInt32()));
        Assert.Equal(new[] { 80 }, root.GetProperty("crossed_today").EnumerateArray().Select(e => e.GetInt32()));
        Assert.DoesNotContain("key", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("url", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TextOutputNamesThePercentResetAndCrossings()
    {
        var report = await Service(_ => Task.FromResult(Session(85))).RunAsync(true, default);

        var text = report.ToText(Zone);

        Assert.Contains("session 85%", text);
        Assert.Contains("resets 2026-11-03T21:00:00+00:00", text);
        Assert.Contains("crossed today: 80", text);
    }

    [Theory]
    [InlineData(typeof(NoCredentialsException), "Claude Code not logged in")]
    [InlineData(typeof(AuthExpiredException), "Login expired")]
    [InlineData(typeof(MissingScopeException), "lacks usage access")]
    public async Task FailuresExitThreeWithAFixedPhraseNotTheRawMessage(Type type, string expected)
    {
        var secret = "sk-ant-oat-SECRET-token-value";
        var report = await Service(_ => throw (Exception)Activator.CreateInstance(type, secret)!).RunAsync(true, default);

        Assert.Equal(3, report.ExitCode);
        Assert.False(report.Ok);
        Assert.Contains(expected, report.Error);
        Assert.DoesNotContain(secret, report.ToJson(Zone));
        Assert.DoesNotContain(secret, report.ToText(Zone));
    }

    [Fact]
    public async Task RateLimitAndUnknownErrorsAlsoExitThreeWithoutTheMessage()
    {
        var limited = await Service(_ => throw new RateLimitedException(null)).RunAsync(true, default);
        Assert.Equal(3, limited.ExitCode);
        Assert.Contains("rate limited", limited.Error);

        var odd = await Service(_ => throw new InvalidOperationException("Bearer abc.def.ghi")).RunAsync(true, default);
        Assert.Equal(3, odd.ExitCode);
        Assert.DoesNotContain("Bearer", odd.ToJson(Zone));
    }

    [Fact]
    public async Task NoLimitsAndNoSpendIsNoData()
    {
        var empty = new UsageSnapshot(Array.Empty<UsageLimit>(), null, Now);

        var report = await Service(_ => Task.FromResult(empty)).RunAsync(true, default);

        Assert.Equal(3, report.ExitCode);
        Assert.Equal("no usage data", report.Error);
    }

    [Fact]
    public async Task ACachedReadingIsServedWithinTheTtlAndRefetchedAfterItOrWithFresh()
    {
        var calls = 0;
        var time = new FixedTime(Now);
        var service = Service(_ => { calls++; return Task.FromResult(Session(50)); }, time: time);

        await service.RunAsync(false, default);
        await service.RunAsync(false, default);
        Assert.Equal(1, calls);

        await service.RunAsync(true, default);
        Assert.Equal(2, calls);

        time.Now = Now.AddSeconds(61);
        await service.RunAsync(false, default);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task FailuresAreNotCached()
    {
        var calls = 0;
        var service = Service(_ => { calls++; throw new RateLimitedException(null); });

        await service.RunAsync(false, default);
        await service.RunAsync(false, default);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TheCacheFileHoldsOnlyTheReading()
    {
        await Service(_ => Task.FromResult(Session(50))).RunAsync(true, default);

        var text = File.ReadAllText(Path.Combine(_dir, "status-cache.json"));

        Assert.Contains("\"Percent\":50", text);
        Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
    }
}

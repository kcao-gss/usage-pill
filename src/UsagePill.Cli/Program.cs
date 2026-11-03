using System.Net.Http;
using UsagePill.Claude;
using UsagePill.Pacing;
using UsagePill.Settings;
using UsagePill.Status;
using UsagePill.Webhook;

namespace UsagePill.Cli;

public static class Program
{
    private const string Usage = """
        usage-pill status [--json] [--fresh]

          Prints the pill's headline usage % (session %, or Today for a spend-only account), spend,
          the reset time, and which webhook thresholds were crossed today.
          --json    one line of JSON instead of text
          --fresh   skip the 60 second cache and read the usage endpoint now

        Exit codes: 0 under 80%, 1 at 80% or more, 2 at 100% or more, 3 on an error or no data.
        """;

    public static async Task<int> Main(string[] args)
    {
        var rest = args.Skip(1).ToArray();
        var known = new[] { "--json", "--fresh" };
        if (args.Length == 0 || args[0] != "status" || rest.Any(a => !known.Contains(a)))
        {
            var help = args.Any(a => a is "-h" or "--help" or "help");
            (help ? Console.Out : Console.Error).WriteLine(Usage);
            return help ? 0 : 3;
        }

        var zone = TimeZoneInfo.Local;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        var provider = new ClaudeUsageProvider(ClaudeCredentialResolver.Default(), http, TimeProvider.System);
        var service = new StatusService(
            provider.FetchAsync,
            new SpendLedgerStore(SpendLedgerStore.DefaultPath()),
            new WebhookStateStore(WebhookStateStore.DefaultPath()),
            () => WebhookConfig.Load(WebhookConfig.DefaultPath(), Environment.GetEnvironmentVariable)?.Thresholds
                  ?? WebhookConfig.DefaultThresholds,
            new StatusCache(StatusCache.DefaultPath(), StatusCache.DefaultTtl),
            TimeProvider.System,
            zone);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        StatusReport report;
        try
        {
            report = await service.RunAsync(rest.Contains("--fresh"), timeout.Token);
        }
        catch (OperationCanceledException)
        {
            report = StatusReport.Failure("timed out reading usage", WebhookConfig.DefaultThresholds);
        }

        Console.Out.Write(rest.Contains("--json") ? report.ToJson(zone) + "\n" : report.ToText(zone));
        return report.ExitCode;
    }
}

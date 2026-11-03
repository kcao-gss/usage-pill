using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using UsagePill.Settings;
using UsagePill.Webhook;

namespace UsagePill.Ui;

public partial class SettingsWindow : Window
{
    private AppSettings _current;
    private bool _loading = true;
    private readonly List<(RadioButton Swatch, string Hex)> _swatches = new();
    private readonly WebhookSettingsService _webhook;
    private readonly Func<int?> _headlinePercent;

    public SettingsWindow(AppSettings current, WebhookSettingsService webhook, Func<int?> headlinePercent)
    {
        InitializeComponent();
        _current = current;
        _webhook = webhook;
        _headlinePercent = headlinePercent;
        LoadWebhook();

        RingWeeklyAll.IsChecked = current.Rings.WeeklyAll;
        RingWeeklyPerModel.IsChecked = current.Rings.WeeklyPerModel;
        RingSize.Value = current.RingSizePx;
        Vertical.IsChecked = current.Orientation == PillOrientation.Vertical;
        ResetText.IsChecked = current.ShowResetTimeText;
        OpacitySlider.Value = current.Opacity * 100;
        Interval.Value = current.PollIntervalMinutes;
        Threshold.Value = current.WarnThresholdPercent;
        StartWithWindows.IsChecked = current.StartWithWindows;
        BackgroundRadio(current.Background).IsChecked = true;
        BuildSwatches(current.RingColor);

        _loading = false;
        Hook();
        UpdateLabels();
    }

    public event EventHandler<AppSettings>? SettingsChanged;

    /// <summary>
    /// Reconciles the checkbox with a Start-with-Windows state decided elsewhere (the tray menu
    /// toggle, or the actual Startup folder contents at startup), without republishing it back
    /// out as a fresh SettingsChanged event.
    /// </summary>
    public void SetStartWithWindows(bool enabled)
    {
        _loading = true;
        StartWithWindows.IsChecked = enabled;
        _current = _current with { StartWithWindows = enabled };
        _loading = false;
    }

    private void Hook()
    {
        RingWeeklyAll.Checked += (_, _) => Publish();
        RingWeeklyAll.Unchecked += (_, _) => Publish();
        RingWeeklyPerModel.Checked += (_, _) => Publish();
        RingWeeklyPerModel.Unchecked += (_, _) => Publish();
        Vertical.Checked += (_, _) => Publish();
        Vertical.Unchecked += (_, _) => Publish();
        ResetText.Checked += (_, _) => Publish();
        ResetText.Unchecked += (_, _) => Publish();
        StartWithWindows.Checked += (_, _) => Publish();
        StartWithWindows.Unchecked += (_, _) => Publish();
        RingSize.ValueChanged += (_, _) => Publish();
        OpacitySlider.ValueChanged += (_, _) => Publish();
        Interval.ValueChanged += (_, _) => Publish();
        Threshold.ValueChanged += (_, _) => Publish();
        foreach (var background in Enum.GetValues<BackgroundTheme>())
        {
            BackgroundRadio(background).Checked += (_, _) => Publish();
        }
        foreach (var (swatch, _) in _swatches)
        {
            swatch.Checked += (_, _) => Publish();
        }
    }

    private RadioButton BackgroundRadio(BackgroundTheme background) => background switch
    {
        BackgroundTheme.Dark => BackgroundDark,
        BackgroundTheme.Light => BackgroundLight,
        BackgroundTheme.Amoled => BackgroundAmoled,
        _ => BackgroundSystem,
    };

    private void BuildSwatches(string current)
    {
        var style = (Style)FindResource("Swatch");
        foreach (var (name, hex) in PillTheme.RingSwatches)
        {
            var swatch = new RadioButton
            {
                Style = style,
                Background = new SolidColorBrush(PillTheme.ParseRingColor(hex)),
                ToolTip = name,
                // A hand-written color from settings.json matches no swatch, so none is checked.
                IsChecked = hex == current,
            };
            AutomationProperties.SetName(swatch, name + " rings");
            RingColors.Children.Add(swatch);
            _swatches.Add((swatch, hex));
        }
    }

    private void Publish()
    {
        if (_loading) return;

        _current = _current with
        {
            Rings = new RingSwitches
            {
                Session = true,
                WeeklyAll = RingWeeklyAll.IsChecked == true,
                WeeklyPerModel = RingWeeklyPerModel.IsChecked == true,
            },
            RingSizePx = (int)RingSize.Value,
            Orientation = Vertical.IsChecked == true ? PillOrientation.Vertical : PillOrientation.Horizontal,
            ShowResetTimeText = ResetText.IsChecked == true,
            Opacity = OpacitySlider.Value / 100,
            PollIntervalMinutes = (int)Interval.Value,
            WarnThresholdPercent = (int)Threshold.Value,
            StartWithWindows = StartWithWindows.IsChecked == true,
            Background = Enum.GetValues<BackgroundTheme>().First(b => BackgroundRadio(b).IsChecked == true),
            RingColor = _swatches.FirstOrDefault(s => s.Swatch.IsChecked == true).Hex ?? _current.RingColor,
        };

        UpdateLabels();
        SettingsChanged?.Invoke(this, _current.Normalized());
    }

    private void UpdateLabels()
    {
        RingSizeLabel.Text = ((int)RingSize.Value).ToString(CultureInfo.InvariantCulture) + " px";
        OpacityLabel.Text = ((int)OpacitySlider.Value).ToString(CultureInfo.InvariantCulture) + "%";
        IntervalLabel.Text = ((int)Interval.Value).ToString(CultureInfo.InvariantCulture) + " min";
        ThresholdLabel.Text = ((int)Threshold.Value).ToString(CultureInfo.InvariantCulture) + "%";
    }

    private static readonly Brush Good = new SolidColorBrush(Color.FromRgb(0x3E, 0xCF, 0x8E));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x6B));

    private WebhookEdit ReadForm() => new(WebhookUrl.Text, WebhookKey.Password, WebhookThresholds.Text, WebhookEnabled.IsChecked == true);

    /// <summary>Fills the webhook column from webhook.json. The key is never loaded into a control, only whether it exists.</summary>
    private void LoadWebhook()
    {
        var view = _webhook.Read();
        WebhookEnabled.IsChecked = view.Enabled;
        WebhookUrl.Text = view.Url;
        WebhookThresholds.Text = view.Thresholds;
        WebhookKey.Clear();
        KeyStatus.Text = view.KeySet ? "set" : "not set";
        KeyStatus.Foreground = view.KeySet ? Good : Bad;

        var overrides = new List<string>();
        if (view.UrlFromEnv) overrides.Add("URL");
        if (view.KeyFromEnv) overrides.Add("key");
        if (view.ThresholdsFromEnv) overrides.Add("thresholds");
        EnvNote.Text = "Environment variables override the file for: " + string.Join(", ", overrides) + ".";
        EnvNote.Visibility = overrides.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        ActiveStatus.Text = view.Active ? "Active: posting on threshold crossings." : "Not active: " + (!view.Enabled ? "disabled." : "set a URL and a key.");
        ActiveStatus.Foreground = view.Active ? Good : Brushes.Gainsboro;
        LastSent.Text = "Last sent: " + (WebhookSettingsService.DescribeLast(view.Last) ?? "never");
    }

    private void ShowFormError(string? error)
    {
        WebhookError.Text = error;
        WebhookError.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnWebhookSave(object sender, RoutedEventArgs e)
    {
        var error = _webhook.Save(ReadForm());
        ShowFormError(error);
        if (error is null) LoadWebhook();
    }

    private async void OnWebhookTest(object sender, RoutedEventArgs e)
    {
        ShowFormError(WebhookSettingsService.Validate(ReadForm()));
        if (WebhookError.Visibility == Visibility.Visible) return;

        WebhookTest.IsEnabled = false;
        TestStatus.Visibility = Visibility.Visible;
        TestStatus.Foreground = Brushes.Gainsboro;
        TestStatus.Text = "Test: sending...";
        try
        {
            var result = await _webhook.TestAsync(ReadForm(), _headlinePercent());
            TestStatus.Text = "Test: " + WebhookSettingsService.DescribeResult(result);
            TestStatus.Foreground = result.Ok ? Good : Bad;
            LastSent.Text = "Last sent: " + (WebhookSettingsService.DescribeLast(_webhook.Read().Last) ?? "never");
        }
        finally
        {
            WebhookTest.IsEnabled = true;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}

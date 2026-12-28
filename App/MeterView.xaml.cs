using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CodexMeter.Core;
using Microsoft.Win32;

namespace CodexMeter;

public partial class MeterView : UserControl
{
    private Border[] _bars = Array.Empty<Border>();
    private UsageSnapshot? _snapshot;

    public event EventHandler? ExpandedChanged;
    public event EventHandler? IncludeReviewsChanged;
    public event EventHandler? PeriodChanged;

    public MeterView()
    {
        InitializeComponent();
        PeriodPicker.ItemsSource = Enum.GetValues<UsagePeriod>().Select(p => new { Period = p, Label = p.Label() });
        Period = UsagePeriod.Last24Hours;
        PeriodPicker.SelectionChanged += (_, _) => PeriodChanged?.Invoke(this, EventArgs.Empty);
        Loaded += (_, _) =>
        {
            ApplyTheme();
            SystemEvents.UserPreferenceChanged += OnThemeChanged;
        };
        Unloaded += (_, _) => SystemEvents.UserPreferenceChanged -= OnThemeChanged;
    }

    public UsagePeriod Period
    {
        get => PeriodPicker.SelectedValue is UsagePeriod value ? value : UsagePeriod.Last24Hours;
        set => PeriodPicker.SelectedValue = value;
    }

    private void ResizeChart(int count)
    {
        if (_bars.Length == count) return;
        Chart.Children.Clear();
        Chart.Columns = count;
        _bars = new Border[count];
        for (int i = 0; i < _bars.Length; i++)
        {
            var bar = new Border
            {
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(1.5, 0, 1.5, 0),
                Height = 2,
                Opacity = 0.18
            };
            bar.SetResourceReference(Border.BackgroundProperty, "MeterAccent");
            _bars[i] = bar;
            // Keep zero-count columns hoverable, too.
            var slot = new Border { Background = Brushes.Transparent, Child = bar };
            ToolTipService.SetInitialShowDelay(slot, 180);
            Chart.Children.Add(slot);
        }
    }

    public bool Expanded
    {
        get => Details.Visibility == Visibility.Visible;
        set
        {
            if (Expanded == value) return;
            if (!value && Details.IsKeyboardFocusWithin) Summary.Focus();
            Details.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            Width = value ? 368 : 306;
            Chart.Height = value ? 60 : 24;
            ActionLabel.Text = value ? "收起" : "详情";
            Chevron.Angle = value ? 180 : 0;
            AutomationProperties.SetName(Summary, value ? "收起用量详情" : "展开用量详情");
            if (_snapshot != null) DrawChart(_snapshot);
            ExpandedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IncludeReviews
    {
        get => ReviewOption.IsChecked == true;
        set => ReviewOption.IsChecked = value;
    }

    private void ToggleDetails(object sender, RoutedEventArgs e) => Expanded = !Expanded;

    private void OnReviewChanged(object sender, RoutedEventArgs e) =>
        IncludeReviewsChanged?.Invoke(this, EventArgs.Empty);

    public void SetStatus(string? message)
    {
        Status.Text = message ?? string.Empty;
        Status.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    public void Render(UsageSnapshot snapshot)
    {
        _snapshot = snapshot;
        var total = snapshot.Total;
        ShowTotals(Calls, Tokens, total);
        ShowTotals(MainCalls, MainTokens, snapshot.Main);
        ShowTotals(AgentCalls, AgentTokens, snapshot.Agents);
        ShowTotals(ReviewCalls, ReviewTokens, snapshot.Reviews);
        CacheInput.Text = Number(total.Cached);
        UncachedInput.Text = Number(total.Input - total.Cached);
        Output.Text = Number(total.Output);
        CacheRate.Text = total.Input == 0 ? "输入缓存占比 —"
            : FormattableString.Invariant($"输入缓存占比 {100d * total.Cached / total.Input:F2}%");
        AutomationProperties.SetHelpText(Summary, $"{snapshot.Period.Label()}模型调用 {Calls.Text} 次，总 Token {Number(total.Tokens)}");
        DrawChart(snapshot);
    }

    private static void ShowTotals(TextBlock calls, TextBlock tokens, Totals totals)
    {
        calls.Text = Number(totals.Calls);
        tokens.Text = totals.Tokens switch
        {
            >= 100_000_000 => FormattableString.Invariant($"{totals.Tokens / 100_000_000d:F2} 亿"),
            >= 10_000 => FormattableString.Invariant($"{totals.Tokens / 10_000d:F2} 万"),
            _ => Number(totals.Tokens)
        };
        tokens.ToolTip = Number(totals.Tokens) + " Token";
    }

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private void DrawChart(UsageSnapshot snapshot)
    {
        ResizeChart(snapshot.Buckets.Length);
        bool hourly = snapshot.Period.IsHourly();
        IntervalLabel.Text = hourly ? "每小时调用" : "每 24 小时调用";
        PeakLabel.Text = hourly ? "单小时峰值" : "单日峰值";
        var start = snapshot.Start;
        StartTime.Text = start.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
        EndTime.Text = snapshot.AsOf.ToLocalTime().ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
        long max = snapshot.Buckets.Max();
        Peak.Text = "—";
        for (int i = 0; i < _bars.Length; i++)
        {
            var n = snapshot.Buckets[i];
            var step = hourly ? 1 : 24;
            var from = start.AddHours(i * step).ToLocalTime();
            var to = i == _bars.Length - 1 ? snapshot.AsOf.ToLocalTime() : start.AddHours((i + 1) * step).ToLocalTime();
            var label = hourly
                ? FormattableString.Invariant($"{from:HH:mm}–{to:HH:mm} · {n:N0} 次")
                : FormattableString.Invariant($"{from:MM/dd}–{to:MM/dd} · {n:N0} 次");
            if (n == max && n > 0) Peak.Text = label;
            var bar = _bars[i];
            bar.Height = n == 0 ? 2 : Math.Max(3, Chart.Height * n / max);
            bar.Opacity = n == 0 ? 0.18 : n == max ? 1 : 0.68;
            ((Border)Chart.Children[i]).ToolTip = FormattableString.Invariant(
                $"{from:MM/dd HH:mm}–{to:MM/dd HH:mm} · {n:N0} 次");
        }
    }

    private void OnThemeChanged(object sender, UserPreferenceChangedEventArgs e) =>
        Dispatcher.InvokeAsync(ApplyTheme);

    private void ApplyTheme()
    {
        bool dark = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;
        Brush Pick(string light, string night, Brush contrast)
        {
            if (SystemParameters.HighContrast) return contrast;
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze();
            return brush;
        }
        Resources["MeterSheet"] = Pick("#FFFFFF", "#182326", SystemColors.WindowBrush);
        Resources["MeterInk"] = Pick("#18272B", "#ECF3F3", SystemColors.WindowTextBrush);
        Resources["MeterMuted"] = Pick("#53676A", "#ACBFC1", SystemColors.WindowTextBrush);
        Resources["MeterAccent"] = Pick("#00766D", "#60D6C4", SystemColors.HotTrackBrush);
        Resources["MeterLine"] = Pick("#DCE6E4", "#34484C", SystemColors.WindowTextBrush);
        Resources["MeterHover"] = Pick("#F5FAF9", "#1B2A2C", SystemColors.WindowBrush);
    }
}

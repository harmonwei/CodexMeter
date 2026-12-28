using System;
using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using CodexMeter.Core;
using Forms = System.Windows.Forms;

namespace CodexMeter;

internal sealed class MeterWindow : Window
{
    private readonly MeterView _view = new();
    private readonly Preferences _prefs;
    private readonly Forms.NotifyIcon _tray;
    private readonly Forms.ContextMenuStrip _menu = new();
    private readonly System.Drawing.Icon _icon;
    private readonly UsageMonitor _monitor;
    private WindowPlacement? _placement;
    private Point? _press;
    private bool _quitting;

    public MeterWindow()
    {
        Title = "CodexMeter";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        try { _prefs = Preferences.Load(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            _prefs = new();
            MessageBox.Show("无法读取 CodexMeter 设置，本次使用默认设置。", Title);
        }
        Topmost = _prefs.Topmost;
        if (!Enum.IsDefined(_prefs.Period)) _prefs.Period = UsagePeriod.Last24Hours;
        _view.Period = _prefs.Period;
        _view.IncludeReviews = _prefs.IncludeReviews;
        _view.SetStatus("正在读取本机用量…");
        var container = new Border { Margin = new Thickness(12), Child = _view };
        container.Effect = new DropShadowEffect
        {
            Color = Color.FromRgb(10, 30, 32), BlurRadius = 14, ShadowDepth = 3, Opacity = 0.18
        };
        Content = new ScrollViewer
        {
            Content = container, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };

        using (var stream = Application.GetResourceStream(new Uri("Meter.ico", UriKind.Relative)).Stream)
            _icon = new System.Drawing.Icon(stream, 32, 32);
        _tray = new Forms.NotifyIcon { Icon = _icon, Text = Title, ContextMenuStrip = _menu };
        _monitor = new UsageMonitor(_prefs.IncludeReviews, _prefs.Period, PostUsage);
        SetupMenu();
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Toggle(); };
        _tray.Visible = true;

        SourceInitialized += (_, _) => _placement = new WindowPlacement(this, _prefs);
        Loaded += (_, _) => _placement?.Restore();
        _view.ExpandedChanged += (_, _) => Dispatcher.InvokeAsync(
            () => _placement?.Restore(), DispatcherPriority.Loaded);
        _view.PeriodChanged += (_, _) =>
        {
            _prefs.Period = _view.Period;
            _monitor.SelectPeriod(_prefs.Period);
            Save();
        };
        _view.IncludeReviewsChanged += (_, _) =>
        {
            _prefs.IncludeReviews = _view.IncludeReviews;
            _monitor.IncludeReviews(_prefs.IncludeReviews);
            Save();
        };
        _view.Summary.PreviewMouseLeftButtonDown += (_, e) => _press = e.GetPosition(this);
        PreviewMouseLeftButtonUp += (_, _) => _press = null;
        PreviewMouseMove += OnMouseMove;
        PreviewMouseRightButtonUp += (_, e) =>
        {
            _menu.Show(Forms.Cursor.Position);
            e.Handled = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _view.PeriodPicker.IsDropDownOpen) return;
            if (_view.Expanded) _view.Expanded = false;
            else Hide();
            e.Handled = true;
        };
    }

    private void PostUsage(UsageSnapshot? snapshot, string? status)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_quitting || (snapshot != null && snapshot.Period != _view.Period)) return;
            if (snapshot != null)
            {
                _view.Render(snapshot);
                _tray.Text = $"CodexMeter · {snapshot.Period.Label()}\n{snapshot.Total.Calls:N0} 次 · {snapshot.Total.Tokens:N0} Token";
            }
            _view.SetStatus(status);
        });
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_press is not Point start || e.LeftButton != MouseButtonState.Pressed || _placement == null) return;
        var distance = e.GetPosition(this) - start;
        if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _press = null;
        Mouse.Capture(null);
        if (Mouse.LeftButton != MouseButtonState.Pressed) return;
        _placement.Drag();
        Save();
    }

    private void SetupMenu()
    {
        _menu.ShowImageMargin = false;
        _menu.ShowCheckMargin = true;
        var show = new Forms.ToolStripMenuItem("隐藏浮窗", null, (_, _) => Toggle());
        _menu.Items.Add(show);
        _menu.Items.Add("刷新统计", null, (_, _) => _monitor.Rescan());
        _menu.Items.Add(new Forms.ToolStripSeparator());
        var pin = new Forms.ToolStripMenuItem("始终置顶", null, (_, _) =>
        {
            _prefs.Topmost = Topmost = !Topmost;
            Save();
        });
        _menu.Items.Add(pin);
        var auto = new Forms.ToolStripMenuItem("开机自启", null, (_, _) =>
        {
            try { Preferences.StartOnLogin = !Preferences.StartOnLogin; }
            catch (Exception e) { ShowFailure("无法修改开机自启", e); }
        });
        _menu.Items.Add(auto);
        _menu.Items.Add("重置位置", null, (_, _) =>
        {
            _prefs.Display = null;
            Reveal();
            Save();
        });
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add("退出 CodexMeter", null, (_, _) =>
        {
            _quitting = true;
            Close();
        });
        _menu.Opening += (_, _) =>
        {
            show.Text = IsVisible ? "隐藏浮窗" : "显示浮窗";
            pin.Checked = Topmost;
            try { auto.Checked = Preferences.StartOnLogin; }
            catch (Exception e) { auto.Enabled = false; auto.ToolTipText = e.Message; }
        };
    }

    private void Save()
    {
        try { _prefs.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowFailure("无法保存设置", e);
        }
    }

    private void ShowFailure(string action, Exception e) =>
        MessageBox.Show(this, $"{action}。\n{e.Message}", Title, MessageBoxButton.OK, MessageBoxImage.Warning);

    internal void Reveal()
    {
        if (_quitting) return;
        Show();
        Activate();
        _placement?.Restore();
    }

    private void Toggle()
    {
        if (IsVisible) Hide();
        else Reveal();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_quitting)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _quitting = true;
        _tray.Visible = false;
        _tray.Dispose();
        _menu.Dispose();
        _icon.Dispose();
        _monitor.Dispose();
        base.OnClosed(e);
    }
}

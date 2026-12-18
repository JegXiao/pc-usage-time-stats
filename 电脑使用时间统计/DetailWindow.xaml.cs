using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using TextBlock = System.Windows.Controls.TextBlock;
using Rectangle = System.Windows.Shapes.Rectangle;
using Image = System.Windows.Controls.Image;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace ComputerUsageStats;

public partial class DetailWindow : Window
{
    private readonly UsageStore _store;
    private int _currentTab; // 0=今天, 1=过去7天, 2=过去30天

    private static readonly Color BarColor = Color.FromRgb(0x3D, 0x7E, 0xF5);
    private static readonly Color AvgColor = Color.FromRgb(0x3D, 0x7E, 0xF5);

    // 无图标时的回退配色（与小组件一致）
    private static readonly Color[] RankPalette =
    {
        Color.FromRgb(0x3D, 0x7E, 0xF5),
        Color.FromRgb(0xF5, 0xC1, 0x3D),
        Color.FromRgb(0x4C, 0xC4, 0x5E),
        Color.FromRgb(0xF2, 0x8C, 0x28),
        Color.FromRgb(0x9B, 0x6B, 0xF0),
    };

    public DetailWindow(UsageStore store, AppUsageTracker? tracker = null)
    {
        InitializeComponent();
        _store = store;
        _tracker = tracker;

        if (AppSettings.Instance.DetailWidth > 200 && AppSettings.Instance.DetailHeight > 200)
        {
            Width = AppSettings.Instance.DetailWidth;
            Height = AppSettings.Instance.DetailHeight;
        }
        if (AppSettings.Instance.DetailLeft >= 0 && AppSettings.Instance.DetailTop >= 0)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = AppSettings.Instance.DetailLeft;
            Top = AppSettings.Instance.DetailTop;
        }

        // 每秒刷新"最后使用"标签（只更新文本，不重建列表，滚动位置不受影响）
        _badgeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _badgeTimer.Tick += (_, _) => UpdateBadges();
        _badgeTimer.Start();

        ApplyTheme();
        SwitchTab(0);
    }

    private readonly AppUsageTracker? _tracker;
    private readonly DispatcherTimer _badgeTimer;
    private readonly List<(string App, TextBlock Badge)> _badges = new();

    private void UpdateBadges()
    {
        foreach (var (app, badge) in _badges)
        {
            var text = RelativeText(app);
            if (text == null)
            {
                badge.Visibility = Visibility.Collapsed;
                continue;
            }
            badge.Text = text;
            badge.Visibility = Visibility.Visible;
        }
    }

    /// <summary>最后使用时间的人类可读描述；无记录返回 null。</summary>
    private string? RelativeText(string app)
    {
        // 只有查看"包含今天"的区间时，"多久之前"才有意义
        if (_tracker == null || _anchorDate.Date != DateTime.Today)
            return null;

        if (!_tracker.TryGetLastSeen(app, out var when))
            return null;

        var delta = DateTime.Now - when;
        if (delta < TimeSpan.FromSeconds(3)) return "刚刚使用";
        if (delta < TimeSpan.FromSeconds(60)) return $"{(int)delta.TotalSeconds} 秒前";
        if (delta < TimeSpan.FromMinutes(60)) return $"{(int)delta.TotalMinutes} 分钟前";
        if (delta < TimeSpan.FromHours(24)) return $"{(int)delta.TotalHours} 小时前";
        return $"{(int)delta.TotalDays} 天前";
    }

    /// <summary>窗口/画布尺寸变化时只重绘图表（不动排行，避免滚动条抖动引发循环重绘）。</summary>
    private void ChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 10 || !IsLoaded) return;
        if (_currentTab == 0) RefreshToday();
        else if (_currentTab == 1) RefreshWeek();
        else RefreshMonth();
    }

    protected override void OnClosed(EventArgs e)
    {
        _badgeTimer.Stop();
        AppSettings.SaveDetail(Left, Top, Width, Height);
        base.OnClosed(e);
    }

    private void ApplyTheme()
    {
        bool dark = ThemeManager.IsDarkMode();
        var res = Resources;
        byte D(bool d, byte l, byte dr) => d ? dr : l;
        void Set(string k, byte r, byte g, byte b) => res[k] = new SolidColorBrush(Color.FromRgb(r, g, b));

        Set("DetailBgBrush", D(dark, 0xF2, 0x14), D(dark, 0xF3, 0x14), D(dark, 0xF5, 0x14));
        Set("CardBrush", D(dark, 0xFF, 0x26), D(dark, 0xFF, 0x26), D(dark, 0xFF, 0x26));
        Set("TextBrush", D(dark, 0x1A, 0xF2), D(dark, 0x1A, 0xF2), D(dark, 0x1A, 0xF2));
        Set("SubTextBrush", D(dark, 0x8A, 0x9A), D(dark, 0x8A, 0x9A), D(dark, 0x8A, 0x9A));
        Set("BarRestBrush", D(dark, 0xE4, 0x3A), D(dark, 0xE6, 0x3A), D(dark, 0xEA, 0x3A));
        // 周末标签：深色主题用亮红、浅色主题用深红，保证两种主题下都清晰
        Set("WeekendBrush", D(dark, 0xD9, 0xFF), D(dark, 0x53, 0x8A), D(dark, 0x4F, 0x8A));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        source.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SETTINGCHANGE = 0x001A;
        if (msg == WM_SETTINGCHANGE) Dispatcher.BeginInvoke(() => { ApplyTheme(); Refresh(); });
        return IntPtr.Zero;
    }

    // ---- Tab 切换 ----
    private void TabToday_Click(object sender, MouseButtonEventArgs e) => SwitchTab(0);
    private void TabWeek_Click(object sender, MouseButtonEventArgs e) => SwitchTab(1);
    private void TabMonth_Click(object sender, MouseButtonEventArgs e) => SwitchTab(2);

    private void SwitchTab(int tab)
    {
        _currentTab = tab;
        _anchorDate = DateTime.Today; // 切页签回到今天
        TabTodayBg.Background = (Brush)FindResource(tab == 0 ? "BarBrush" : "CardBrush");
        TabWeekBg.Background = (Brush)FindResource(tab == 1 ? "BarBrush" : "CardBrush");
        TabMonthBg.Background = (Brush)FindResource(tab == 2 ? "BarBrush" : "CardBrush");
        TabTodayText.Foreground = (Brush)FindResource(tab == 0 ? "CardBrush" : "TextBrush");
        TabWeekText.Foreground = (Brush)FindResource(tab == 1 ? "CardBrush" : "TextBrush");
        TabMonthText.Foreground = (Brush)FindResource(tab == 2 ? "CardBrush" : "TextBrush");

        Refresh();
    }

    // ---- 日期翻页 ----

    /// <summary>当前视图的锚点日期（今天视图 = 该日；周/月视图 = 区间最后一天）。</summary>
    private DateTime _anchorDate = DateTime.Today;

    /// <summary>当前页签覆盖的天数。</summary>
    private int TabDays => _currentTab switch { 0 => 1, 1 => 7, _ => 30 };

    private void NavPrev_Click(object sender, RoutedEventArgs e)
    {
        var candidate = _anchorDate.AddDays(-TabDays);
        // 保证区间起点不早于最早可查日期
        if (candidate.AddDays(-(TabDays - 1)) < UsageStore.EarliestAvailable)
            candidate = UsageStore.EarliestAvailable.AddDays(TabDays - 1);
        if (candidate == _anchorDate) return;

        _anchorDate = candidate;
        Refresh();
    }

    private void NavNext_Click(object sender, RoutedEventArgs e)
    {
        var candidate = _anchorDate.AddDays(TabDays);
        if (candidate > DateTime.Today) candidate = DateTime.Today;
        if (candidate == _anchorDate) return;

        _anchorDate = candidate;
        Refresh();
    }

    private void UpdateNav()
    {
        int n = TabDays;
        bool atToday = _anchorDate.Date == DateTime.Today;

        if (n == 1)
        {
            NavText.Text = atToday ? "今天" : _anchorDate.ToString("M月d日");
        }
        else
        {
            var start = _anchorDate.AddDays(-(n - 1));
            NavText.Text = atToday
                ? $"{start:M月d日} – 今天"
                : $"{start:M月d日} – {_anchorDate:M月d日}";
        }

        // 边界：不能翻过今天，也不能早于最早可查日期
        NavNext.IsEnabled = !atToday;
        NavPrev.IsEnabled = _anchorDate.AddDays(-(n - 1)) > UsageStore.EarliestAvailable;
    }

    private void Refresh()
    {
        RankingList.Children.Clear();
        ChartCanvas.Children.Clear();
        ChartLabels.Children.Clear();
        PeakHint.Text = "";

        if (_currentTab == 0) RefreshToday();
        else if (_currentTab == 1) RefreshWeek();
        else RefreshMonth();

        RefreshRanking();
        UpdateNav();
    }

    // ---- 今天：纵轴固定60分钟，每10分钟一条横坐标线 ----
    private void RefreshToday()
    {
        var date = _anchorDate;
        var day = _store.GetDay(date.ToString("yyyy-MM-dd"));
        long total = day.Apps.Values.Sum();
        long yesterday = _store.GetDay(date.AddDays(-1).ToString("yyyy-MM-dd")).Apps.Values.Sum();

        SummaryMain.Text = FormatTotal(total);
        long diff = total - yesterday;
        SummarySub.Text = diff >= 0 ? $"比前一天多用 {FormatTotal(diff)}" : $"比前一天少用 {FormatTotal(-diff)}";

        var hours = new long[24];
        foreach (var (k, v) in day.Hours) if (int.TryParse(k, out var h) && h is >= 0 and < 24) hours[h] = v;

        var tips = new List<string>();
        for (int i = 0; i < 24; i++)
            tips.Add($"{i:00}:00 - {(i + 1) % 24:00}:00  ·  {FormatTotal(hours[i])}");

        DrawTodayChart(hours.Select(v => (double)v).ToList(), tips);

        int peakHour = Array.IndexOf(hours, hours.Max());
        PeakHint.Text = total > 0
            ? $"当日最活跃时段：{peakHour:00}:00 - {(peakHour + 2) % 24:00}:00"
            : "";
    }

    private void DrawTodayChart(List<double> values, List<string> tooltips)
    {
        ChartCanvas.Children.Clear();
        ChartLabels.Children.Clear();

        double width = ChartCanvas.ActualWidth;
        if (width < 10) return;
        double height = 160;

        double maxMinutes = 60; // 纵轴锁定60分钟
        double minuteHeight = height / maxMinutes;

        var gridBrush = (Brush)FindResource("BarRestBrush");
        var textBrush = (Brush)FindResource("SubTextBrush");

        // 右侧留出纵轴标注区，网格线/柱子只用左侧绘图区
        const double axisWidth = 30;
        double plotWidth = width > axisWidth + 80 ? width - axisWidth : width;

        // 每10分钟一条横坐标线，右侧标注刻度
        for (int m = 10; m <= 60; m += 10)
        {
            double y = height - m * minuteHeight;
            var line = new Rectangle { Width = plotWidth, Height = 1, Fill = gridBrush, Opacity = 0.4 };
            Canvas.SetLeft(line, 0);
            Canvas.SetTop(line, y);
            ChartCanvas.Children.Add(line);

            var tb = new TextBlock { Text = $"{m}", FontSize = 9, Foreground = textBrush };
            Canvas.SetLeft(tb, plotWidth + 4);
            Canvas.SetTop(tb, Math.Max(0, y - 6));
            ChartCanvas.Children.Add(tb);
        }

        var barBrush = new SolidColorBrush(BarColor);
        int n = values.Count;
        double slot = plotWidth / n;
        double barW = Math.Max(slot - 3, 2);

        for (int i = 0; i < n; i++)
        {
            double minutes = values[i] / 60;
            double h = Math.Min(minutes, maxMinutes) * minuteHeight;
            var bar = new Rectangle
            {
                Width = barW,
                Height = Math.Max(h, 1),
                Fill = barBrush,
                RadiusX = 2, RadiusY = 2,
                ToolTip = tooltips[i]
            };
            ToolTipService.SetInitialShowDelay(bar, 0);
            Canvas.SetLeft(bar, i * slot + (slot - barW) / 2);
            Canvas.SetTop(bar, height - Math.Max(h, 1));
            ChartCanvas.Children.Add(bar);
        }

        // 横轴：24 个小时全标，字号收小并居中避免相邻重叠
        for (int i = 0; i < n; i++)
        {
            var tb = new TextBlock { Text = $"{i:00}", FontSize = 8, Foreground = textBrush };
            tb.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(tb, i * slot + (slot - tb.DesiredSize.Width) / 2);
            Canvas.SetTop(tb, 0);
            ChartLabels.Children.Add(tb);
        }
    }

    // ---- 过去7天 ----
    private void RefreshWeek()
    {
        var days = _store.GetDaysEndingAt(_anchorDate, 7);
        long total = days.Sum(d => d.TotalSeconds);
        long avg = total / 7;

        SummaryMain.Text = $"日均 {FormatTotal(avg)}";
        SummarySub.Text = $"7天总时长 {FormatTotal(total)}";

        DrawDailyChart(days, avg);
    }

    // ---- 过去30天 ----
    private void RefreshMonth()
    {
        var days = _store.GetDaysEndingAt(_anchorDate, 30);
        long total = days.Sum(d => d.TotalSeconds);
        long avg = total / 30;

        SummaryMain.Text = $"日均 {FormatTotal(avg)}";
        SummarySub.Text = $"30天总时长 {FormatTotal(total)}";

        DrawDailyChart(days, avg);
    }

    private void DrawDailyChart(List<(string Date, long TotalSeconds)> days, long avgSeconds)
    {
        ChartCanvas.Children.Clear();
        ChartLabels.Children.Clear();

        double width = ChartCanvas.ActualWidth;
        if (width < 10) return;
        double height = 160;

        var values = days.Select(d => (double)d.TotalSeconds).ToList();
        double max = Math.Max(values.DefaultIfEmpty(0).Max(), 1);

        var gridBrush = (Brush)FindResource("BarRestBrush");
        var textBrush = (Brush)FindResource("SubTextBrush");

        // 右侧留出纵轴标注区
        const double axisWidth = 30;
        double plotWidth = width > axisWidth + 80 ? width - axisWidth : width;

        // 坐标线：每1小时一条，双数小时粗线、单数细线；纵轴在双数小时处标刻度
        double maxHours = max / 3600;
        int gridCount = (int)Math.Floor(maxHours);
        for (int h = 1; h <= gridCount; h++)
        {
            double y = height - (h * 3600 / max) * (height - 12);
            bool even = h % 2 == 0;
            var line = new Rectangle
            {
                Width = plotWidth,
                Height = even ? 1.2 : 0.6,
                Fill = gridBrush,
                Opacity = even ? 0.6 : 0.25
            };
            Canvas.SetLeft(line, 0);
            Canvas.SetTop(line, y);
            ChartCanvas.Children.Add(line);

            // 双数小时标刻度（单数太密）；最大不足2小时时只标1小时线
            if (even || gridCount == 1)
            {
                var tb = new TextBlock { Text = $"{h}", FontSize = 9, Foreground = textBrush };
                Canvas.SetLeft(tb, plotWidth + 4);
                Canvas.SetTop(tb, Math.Max(0, y - 6));
                ChartCanvas.Children.Add(tb);
            }
        }

        // 平均值蓝线
        if (avgSeconds > 0 && avgSeconds < max)
        {
            double yAvg = height - (avgSeconds / max) * (height - 12);
            var avgLine = new Rectangle
            {
                Width = plotWidth,
                Height = 1.5,
                Fill = new SolidColorBrush(AvgColor)
            };
            Canvas.SetLeft(avgLine, 0);
            Canvas.SetTop(avgLine, yAvg);
            ChartCanvas.Children.Add(avgLine);
        }

        var barBrush = new SolidColorBrush(BarColor);
        int n = values.Count;
        double slot = plotWidth / n;
        double barW = Math.Max(slot - 3, 2);
        var culture = CultureInfo.CurrentCulture;

        for (int i = 0; i < n; i++)
        {
            double h = values[i] / max * (height - 12);
            var dt = DateTime.ParseExact(days[i].Date, "yyyy-MM-dd", culture);
            string tip = $"{dt:M月d日 ddd}  ·  {FormatTotal(days[i].TotalSeconds)}";

            var bar = new Rectangle
            {
                Width = barW,
                Height = Math.Max(h, 1),
                Fill = barBrush,
                RadiusX = 2, RadiusY = 2,
                ToolTip = tip
            };
            ToolTipService.SetInitialShowDelay(bar, 0);
            Canvas.SetLeft(bar, i * slot + (slot - barW) / 2);
            Canvas.SetTop(bar, height - Math.Max(h, 1));
            ChartCanvas.Children.Add(bar);

            // 底部标签：第一行日期，第二行星期（单字）
            // 月视图 30 根柱子约 14px/根，字号收小并居中以避免重叠
            bool dense = n > 10;
            double fontSize = dense ? 8 : 9;

            string label = dt == DateTime.Today ? "今" : dt.Day.ToString();
            var tb = new TextBlock { Text = label, FontSize = fontSize, Foreground = textBrush };
            tb.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(tb, Math.Max(0, i * slot + (slot - tb.DesiredSize.Width) / 2));
            Canvas.SetTop(tb, 0);
            ChartLabels.Children.Add(tb);

            var wd = new TextBlock
            {
                Text = WeekChar(dt.DayOfWeek),
                FontSize = fontSize,
                Foreground = IsWeekend(dt.DayOfWeek)
                    ? (Brush)FindResource("WeekendBrush")
                    : textBrush,
                Opacity = IsWeekend(dt.DayOfWeek) ? 1.0 : 0.7,
            };
            wd.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(wd, Math.Max(0, i * slot + (slot - wd.DesiredSize.Width) / 2));
            Canvas.SetTop(wd, dense ? 15 : 16);
            ChartLabels.Children.Add(wd);
        }
    }

    // ---- 排行 ----
    private void RefreshRanking()
    {
        RankingList.Children.Clear();
        _badges.Clear();
        int days = TabDays;
        var all = _store.GetAggregatedAppsEndingAt(_anchorDate, days);

        if (all.Count == 0)
        {
            RankingList.Children.Add(EmptyHint("暂无数据"));
            return;
        }

        // 进度条以全量最大值为基准，避免排序后比例失真
        long max = all.Max(a => a.Seconds);

        // 搜索过滤（汉字/全拼/首字母）
        var filtered = all.Where(a => PinyinSearch.Matches(a.App, SearchBox.Text)).ToList();
        if (filtered.Count == 0)
        {
            RankingList.Children.Add(EmptyHint("没有匹配的应用"));
            return;
        }

        if (_sortMode == 1)
            filtered = filtered.OrderBy(a => a.App, StringComparer.CurrentCulture).ToList();
        else if (_sortMode == 2)
            filtered = filtered.OrderByDescending(a => a.App, StringComparer.CurrentCulture).ToList();

        for (int i = 0; i < filtered.Count; i++)
            RankingList.Children.Add(MakeRankRow(filtered[i].App, filtered[i].Seconds, max, i));

        UpdateBadges();
    }

    private TextBlock EmptyHint(string text) => new()
    {
        Text = text,
        FontSize = 13,
        Foreground = (Brush)FindResource("SubTextBrush"),
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(0, 10, 0, 10),
    };

    /// <summary>0=按时间（降序）, 1=名称升序, 2=名称降序，三态循环。</summary>
    private int _sortMode;

    private void SortButton_Click(object sender, RoutedEventArgs e)
    {
        _sortMode = (_sortMode + 1) % 3;
        SortButton.Content = _sortMode switch
        {
            1 => "名称 ↑",
            2 => "名称 ↓",
            _ => "按时间",
        };
        RefreshRanking();
    }

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        RefreshRanking();
    }

    private UIElement MakeRankRow(string app, long secs, long max, int index)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 5, 0, 5) };

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 软件图标；取不到时用色点（与小组件一致）
        var icon = AppIconProvider.GetIcon(app);
        UIElement marker;
        if (icon != null)
        {
            marker = new Image
            {
                Source = icon,
                Width = 16, Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
        }
        else
        {
            var avg = AppIconProvider.GetAverageColor(app) ?? RankPalette[index % RankPalette.Length];
            marker = new Ellipse
            {
                Width = 8, Height = 8,
                Fill = new SolidColorBrush(avg),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 12, 0),
            };
        }
        Grid.SetColumn(marker, 0);

        var name = new TextBlock
        {
            Text = app,
            FontSize = 12,
            Foreground = (Brush)FindResource("TextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = app
        };
        Grid.SetColumn(name, 1);

        var badge = new TextBlock
        {
            FontSize = 10,
            Foreground = (Brush)FindResource("SubTextBrush"),
            Opacity = 0.85,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
            Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(badge, 2);
        _badges.Add((app, badge));

        var time = new TextBlock
        {
            Text = FormatTotal(secs),
            FontSize = 11,
            Foreground = (Brush)FindResource("SubTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(time, 3);

        top.Children.Add(marker);
        top.Children.Add(name);
        top.Children.Add(badge);
        top.Children.Add(time);

        // 打开所在位置（半透明，悬停变亮；未记录路径则不显示）
        var exePath = AppIconProvider.GetPath(app);
        if (!string.IsNullOrEmpty(exePath))
        {
            var open = new TextBlock
            {
                Text = "↗",
                FontSize = 13,
                Foreground = (Brush)FindResource("SubTextBrush"),
                Opacity = 0.45,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = exePath,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
            };
            open.MouseEnter += (_, _) => open.Opacity = 0.95;
            open.MouseLeave += (_, _) => open.Opacity = 0.45;
            open.MouseLeftButtonDown += (_, _) => OpenInExplorer(exePath);
            Grid.SetColumn(open, 4);
            top.Children.Add(open);
        }

        var barBg = new Rectangle
        {
            Height = 4,
            RadiusX = 2, RadiusY = 2,
            Fill = (Brush)FindResource("BarRestBrush"),
            Margin = new Thickness(0, 4, 0, 0)
        };
        var barFg = new Rectangle
        {
            Height = 4,
            RadiusX = 2, RadiusY = 2,
            Fill = new SolidColorBrush(BarColor),
            Width = Math.Max(22.0 * secs / max, 6),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 0, 0)
        };

        sp.Children.Add(top);
        sp.Children.Add(barBg);
        sp.Children.Add(barFg);
        return sp;
    }

    /// <summary>在资源管理器中打开并选中该 exe。</summary>
    private static void OpenInExplorer(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch
        {
            // 路径已失效（应用被卸载/移动）时静默忽略
        }
    }

    /// <summary>周六、周日用强调色标注。</summary>
    private static bool IsWeekend(DayOfWeek day) =>
        day is DayOfWeek.Saturday or DayOfWeek.Sunday;

    /// <summary>星期对应单字：日 一 二 三 四 五 六。</summary>
    private static string WeekChar(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => "日",
        DayOfWeek.Monday => "一",
        DayOfWeek.Tuesday => "二",
        DayOfWeek.Wednesday => "三",
        DayOfWeek.Thursday => "四",
        DayOfWeek.Friday => "五",
        _ => "六",
    };

    private static string FormatTotal(long totalSeconds)
    {
        var hours = totalSeconds / 3600;
        var minutes = totalSeconds % 3600 / 60;
        if (hours > 0 && minutes > 0) return $"{hours} 小时 {minutes} 分钟";
        if (hours > 0) return $"{hours} 小时";
        if (minutes > 0) return $"{minutes} 分钟";
        return $"{totalSeconds} 秒";
    }
}

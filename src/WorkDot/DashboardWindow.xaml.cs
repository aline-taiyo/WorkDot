using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using WorkDot.Services;

namespace WorkDot;

public partial class DashboardWindow : Window
{
    private sealed record TrendHitPoint(
        int Index,
        double X,
        double ActualY,
        double RequiredY,
        double StandardY,
        DailyWorkRecord Day,
        double CumulativeActual,
        double CumulativeStandard,
        double CumulativeRequired,
        double CumulativeCurrentPace);

    private sealed record DailyBarHitRect(
        int Index,
        double CenterX,
        double TopY,
        Rect Bounds,
        DailyWorkRecord Day,
        double ProjectedMinutes);

    private readonly AppSettingsService _settingsService;
    private readonly DaouAttendanceService _attendanceService;
    private readonly WorkAnalyticsService _analyticsService;
    private readonly DispatcherTimer _liveTimer;

    private int _viewYear = DateTime.Today.Year;
    private int _viewMonth = DateTime.Today.Month;
    private int _selectedWeekIndex = 1;
    private DateOnly _selectedCalendarDate = DateOnly.FromDateTime(DateTime.Today);
    private MonthlyWorkReport? _currentReport;
    private bool _isSyncing;

    // Zero-flicker chart hover state
    private readonly List<TrendHitPoint> _trendHitPoints = [];
    private readonly List<DailyBarHitRect> _dailyBarHits = [];
    private double _trendPlotLeft;
    private double _trendPlotRight;
    private double _dailyPlotLeft;
    private double _dailyPlotRight;
    private int _lastTrendHoverIdx = -1;
    private int _lastDailyHoverIdx = -1;
    private Line? _trendCrosshairLine;
    private Ellipse? _trendHoverHalo;
    private Ellipse? _trendHoverDot;
    private System.Windows.Shapes.Rectangle? _dailyHoverBand;

    public DashboardWindow(
        AppSettingsService settingsService,
        DaouAttendanceService attendanceService,
        WorkAnalyticsService analyticsService)
    {
        _settingsService = settingsService;
        _attendanceService = attendanceService;
        _analyticsService = analyticsService;

        InitializeComponent();
        RestoreWindowBounds();

        _analyticsService.DataChanged += OnAnalyticsDataChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;
        _attendanceService.BridgeConnectionChanged += OnBridgeConnectionChanged;

        _liveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _liveTimer.Tick += (_, _) => RefreshDashboardUi();

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
            }
        };

        Loaded += async (_, _) =>
        {
            if (_settingsService.Current.DashboardMaximized)
            {
                WindowState = WindowState.Maximized;
            }
            ApplyThemePalette();
            RefreshDashboardUi(autoSelectCurrentWeek: true);
            _liveTimer.Start();
            await TriggerMonthSyncAsync(isUserAction: false);
        };

        Closing += (_, _) => SaveWindowBounds();

        SizeChanged += (_, _) =>
        {
            if (_currentReport != null)
            {
                UpdateKpiProgressBars(_currentReport);
            }
        };

        Closed += (_, _) =>
        {
            _liveTimer.Stop();
            _analyticsService.DataChanged -= OnAnalyticsDataChanged;
            _settingsService.SettingsChanged -= OnSettingsChanged;
            _attendanceService.BridgeConnectionChanged -= OnBridgeConnectionChanged;
        };
    }

    private void OnAnalyticsDataChanged() => Dispatcher.Invoke(() => RefreshDashboardUi());

    private void OnSettingsChanged(AppSettings _) => Dispatcher.Invoke(() =>
    {
        ApplyThemePalette();
        RefreshDashboardUi();
    });

    private void OnBridgeConnectionChanged(bool _) => Dispatcher.Invoke(() => RefreshDashboardUi());

    private static SolidColorBrush BrushOf(string hex) =>
        new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

    private static System.Windows.Media.Color ColorOf(string hex) =>
        (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);

    private void ApplyThemePalette()
    {
        bool light = _settingsService.IsEffectiveLightTheme();

        ShellBorder.Background = BrushOf(light ? "#FAFAFA" : "#09090B");
        ShellBorder.BorderBrush = BrushOf(light ? "#E4E4E7" : "#27272A");
        SidebarBorder.Background = BrushOf(light ? "#F4F4F5" : "#0C0C0E");
        SidebarBorder.BorderBrush = BrushOf(light ? "#E4E4E7" : "#1E1E22");
        SidebarFooterDivider.Background = BrushOf(light ? "#E4E4E7" : "#1E1E22");
        BrandBadge.Background = BrushOf(light ? "#FFFFFF" : "#18181B");
        BrandBadge.BorderBrush = BrushOf(light ? "#E4E4E7" : "#27272A");

        SidebarHolidaySummaryBox.Background = BrushOf(light ? "#FFFFFF" : "#111113");
        SidebarHolidaySummaryBox.BorderBrush = BrushOf(light ? "#E4E4E7" : "#222226");
        SidebarHolidayDivider.Background = BrushOf(light ? "#E4E4E7" : "#1F1F23");

        SyncNowBtn.Background = BrushOf(light ? "#09090B" : "#FAFAFA");
        SyncNowBtn.Foreground = BrushOf(light ? "#FAFAFA" : "#09090B");
        SyncNowBtn.BorderBrush = BrushOf(light ? "#09090B" : "#FAFAFA");

        SolidColorBrush cardBg = BrushOf(light ? "#FFFFFF" : "#111113");
        SolidColorBrush cardBd = BrushOf(light ? "#E4E4E7" : "#222226");
        SolidColorBrush titleFg = BrushOf(light ? "#09090B" : "#FAFAFA");
        SolidColorBrush subFg = BrushOf(light ? "#52525B" : "#A1A1AA");

        BrandTitleText.Foreground = titleFg;
        MonthHeaderText.Foreground = titleFg;
        SideWorkingDaysText.Foreground = titleFg;
        SidePublicHolCount.Foreground = titleFg;
        SideCompanyHolCount.Foreground = titleFg;
        SideLeaveCount.Foreground = titleFg;

        foreach (var card in new[]
                 {
                     KpiCardMonthly, KpiCardWeekly,
                     TrendChartCard, DailyBarsCard, WeeklyListCard,
                     WeekSelectorCard, WeeklyChartCard, WeeklyTableCard,
                     CalendarGridCard, DayInspectorCard, HolidayListCard
                 })
        {
            card.Background = cardBg;
            card.BorderBrush = cardBd;
        }

        // Featured Daily Avg card: elevated monochrome surface (no neon/pastel tint!)
        KpiCardDailyAvg.Background = BrushOf(light ? "#FFFFFF" : "#141417");
        KpiCardDailyAvg.BorderBrush = BrushOf(light ? "#D4D4D8" : "#2E2E35");
        KpiRemainingDaysBadge.Background = BrushOf(light ? "#F4F4F5" : "#1F1F24");
        KpiRemainingDaysBadge.BorderBrush = BrushOf(light ? "#E4E4E7" : "#2E2E35");
        KpiRemainingDaysText.Foreground = titleFg;

        KpiMonthlyWorkedText.Foreground = titleFg;
        KpiMonthlyPctText.Foreground = titleFg;
        KpiDailyAvgText.Foreground = titleFg;
        KpiWeeklyWorkedText.Foreground = titleFg;
        KpiDailyAvgSub1.Foreground = light ? BrushOf("#18181B") : BrushOf("#E4E4E7");
        KpiTodayWorkedTopText.Foreground = subFg;
        Kpi1Title.Foreground = subFg;
        Kpi2Title.Foreground = subFg;
        Kpi3Title.Foreground = subFg;

        TrendChartTitle.Foreground = titleFg;
        DailyBarsTitle.Foreground = titleFg;
        WeeklySummaryTitle.Foreground = titleFg;
        WeeklyChartTitleText.Foreground = titleFg;
        SelectedWeekSummaryText.Foreground = subFg;
        CalGridTitle.Foreground = titleFg;
        InspectorDateText.Foreground = titleFg;
        InspectorWorkSummary.Foreground = subFg;
        HolidayListTitle.Foreground = titleFg;

        LegendRequiredSwatch.Background = BrushOf(light ? "#18181B" : "#E4E4E7");
        LegendRequiredText.Foreground = light ? BrushOf("#18181B") : BrushOf("#D4D4D8");

        KpiDailyAvgTrack.Background = BrushOf(light ? "#E4E4E7" : "#222226");
        KpiDailyAvgStdTick.Background = BrushOf(light ? "#09090B" : "#FAFAFA");
        KpiMonthlyTrack.Background = BrushOf(light ? "#E4E4E7" : "#222226");
        KpiWeeklyTrack.Background = BrushOf(light ? "#E4E4E7" : "#222226");
        KpiMonthlyIdealTick.Background = BrushOf(light ? "#09090B" : "#FAFAFA");
    }

    private async Task TriggerMonthSyncAsync(bool isUserAction)
    {
        if (_isSyncing) return;
        _isSyncing = true;
        UpdateSyncStatusVisual("동기화 중...", "#A1A1AA");
        SyncNowBtn.IsEnabled = false;
        SyncNowBtn.Content = "동기화 중...";

        try
        {
            await _analyticsService.SyncMonthAsync(_viewYear, _viewMonth, isUserAction);
        }
        finally
        {
            _isSyncing = false;
            SyncNowBtn.IsEnabled = true;
            SyncNowBtn.Content = "지금 동기화";
            RefreshDashboardUi();
        }
    }

    private void UpdateSyncStatusVisual(string text, string dotHex)
    {
        SyncStatusText.Text = text;
        SyncStatusDot.Fill = BrushOf(dotHex);
    }

    private void RefreshDashboardUi(bool autoSelectCurrentWeek = false)
    {
        var report = _analyticsService.BuildMonthlyReport(_viewYear, _viewMonth);
        _currentReport = report;

        MonthHeaderText.Text = report.MonthTitle;

        if (_selectedCalendarDate.Year != _viewYear || _selectedCalendarDate.Month != _viewMonth)
        {
            DateOnly today = DateOnly.FromDateTime(DateTime.Today);
            _selectedCalendarDate = (today.Year == _viewYear && today.Month == _viewMonth)
                ? today
                : new DateOnly(_viewYear, _viewMonth, 1);
        }

        if (autoSelectCurrentWeek || _selectedWeekIndex < 1 || _selectedWeekIndex > report.Weeks.Count)
        {
            _selectedWeekIndex = report.CurrentWeek?.WeekIndex ?? 1;
        }

        if (!_isSyncing)
        {
            if (!_attendanceService.IsExtensionConnected)
            {
                UpdateSyncStatusVisual("크롬 확장 연결 대기", "#D97706");
            }
            else if (report.HasCalendarData && report.HasAttendanceData)
            {
                string t = report.LastSyncedAt.HasValue ? $" · {report.LastSyncedAt.Value:HH:mm}" : "";
                UpdateSyncStatusVisual($"다우오피스 연동됨{t}", "#10B981");
            }
            else if (report.HasCalendarData)
            {
                UpdateSyncStatusVisual("캘린더 연동됨", "#10B981");
            }
            else
            {
                UpdateSyncStatusVisual("동기화 필요", "#D97706");
            }
        }

        RenderKpiAndSidebar(report);
        RenderWeeklyBreakdownList(report);

        if (OverviewPanel.Visibility == Visibility.Visible)
        {
            RenderTrendChart(report);
            RenderDailyBarsChart(report);
        }
        else if (WeeklyDetailPanel.Visibility == Visibility.Visible)
        {
            RenderWeeklyDetailView(report);
        }
        else if (CalendarPanel.Visibility == Visibility.Visible)
        {
            RenderCalendarTab(report);
        }

        FooterSourceText.Text = $"{report.CalendarSourceLabel}  ·  {report.AttendanceSourceLabel}";
        FooterCalcTimeText.Text = $"기준 {report.CalculatedAt:MM-dd HH:mm}  ·  일 {report.StandardDailyMinutes / 60.0:0.#}h";
    }

    private void RenderKpiAndSidebar(MonthlyWorkReport r)
    {
        bool light = _settingsService.IsEffectiveLightTheme();

        // Simulation active indicator in top bar
        if (r.ManualOverrideCount > 0)
        {
            ClearSimulationsBtn.Content = $"시뮬레이션 {r.ManualOverrideCount}건 · 초기화";
            ClearSimulationsBtn.Visibility = Visibility.Visible;
        }
        else
        {
            ClearSimulationsBtn.Visibility = Visibility.Collapsed;
        }

        // KPI 1: Monthly Worked
        KpiMonthlyWorkedText.Text = WorkAnalyticsService.FormatHoursMinutes(r.TotalEffectiveWorkedMinutes);
        KpiMonthlyTargetText.Text = $"/ {r.MonthlyTargetMinutes / 60.0:0.#}h";
        double pct = r.MonthlyTargetMinutes > 0 ? (r.TotalEffectiveWorkedMinutes / r.MonthlyTargetMinutes) * 100.0 : 0.0;
        KpiMonthlyPctText.Text = $"{pct:0.1}%";

        string leaveNote = r.TotalCreditedLeaveMinutes > 0 ? $" · 휴가 {r.TotalCreditedLeaveMinutes / 60.0:0.#}h" : "";
        KpiMonthlySubLeft.Text = $"실근무 {WorkAnalyticsService.FormatHoursMinutes(r.TotalActualWorkedMinutes)}{leaveNote}";
        KpiCardMonthly.ToolTip = null;

        if (r.IsTargetAchieved)
        {
            double extra = Math.Max(0.0, r.TotalEffectiveWorkedMinutes - r.MonthlyTargetMinutes);
            KpiMonthlyDeltaText.Text = $"목표 달성 (+{WorkAnalyticsService.FormatHoursMinutes(extra)})";
            KpiMonthlyDeltaText.Foreground = BrushOf("#10B981");
        }
        else
        {
            KpiMonthlyDeltaText.Text = $"기준 대비 {WorkAnalyticsService.FormatHoursMinutes(r.SurplusOrDeficitMinutes, signed: true)}";
            KpiMonthlyDeltaText.Foreground = r.SurplusOrDeficitMinutes >= -5
                ? BrushOf("#10B981")
                : (r.SurplusOrDeficitMinutes >= -120 ? BrushOf("#D97706") : BrushOf("#DC2626"));
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateKpiProgressBars(r));

        // KPI 2: Required Daily Average (Crisp Monochrome + Semantic Status)
        double remainingTotalDays = r.RemainingWorkingDaysAfterToday + (r.IsTodayActiveWorkingDay ? 1.0 : 0.0);
        KpiRemainingDaysText.Text = r.IsTargetAchieved
            ? "목표 완료"
            : (r.IsTodayActiveWorkingDay ? $"오늘 포함 {remainingTotalDays:0.#}일" : $"잔여 {r.RemainingWorkingDaysAfterToday:0.#}일");

        bool showTodayWorked = r.IsTodayActiveWorkingDay || r.TodayWorkedMinutes > 0.5;
        KpiTodayWorkedTopText.Visibility = showTodayWorked ? Visibility.Visible : Visibility.Collapsed;
        KpiTodayWorkedTopText.Text = $"오늘 실근무 {WorkAnalyticsService.FormatHoursMinutes(r.TodayWorkedMinutes)}";

        if (r.IsTargetAchieved)
        {
            KpiDailyAvgText.Text = "0h 00m";
            KpiDailyAvgUnitText.Text = "달성";
            KpiDailyAvgText.Foreground = BrushOf("#10B981");
            KpiDailyAvgSub1.Text = "이번 달 소정근로시간을 모두 달성했습니다.";
            KpiDailyAvgSub2.Text = $"목표 {WorkAnalyticsService.FormatHoursMinutes(r.MonthlyTargetMinutes)}";
        }
        else if (r.IsTodayActiveWorkingDay && r.RemainingWorkingDaysAfterToday <= 0.01)
        {
            KpiDailyAvgText.Text = WorkAnalyticsService.FormatHoursMinutes(r.RemainingTargetMinutes);
            KpiDailyAvgUnitText.Text = "오늘 마감";
            KpiDailyAvgText.Foreground = r.RemainingTargetMinutes > r.StandardDailyMinutes
                ? BrushOf("#D97706")
                : BrushOf(light ? "#09090B" : "#FAFAFA");
            string eta = r.EstimatedClockOutToday.HasValue ? $" · 예상 퇴근 {r.EstimatedClockOutToday.Value:HH:mm}" : "";
            KpiDailyAvgSub1.Text = $"오늘 남은 시간 {WorkAnalyticsService.FormatHoursMinutes(r.TodayRemainingRecommendedMinutes)}{eta}";
            double todayGoal = r.TodayWorkedMinutes + r.TodayRemainingRecommendedMinutes;
            double todayPct = todayGoal > 0 ? Math.Clamp((r.TodayWorkedMinutes / todayGoal) * 100.0, 0.0, 100.0) : 0.0;
            KpiDailyAvgSub2.Text = $"진행 {todayPct:0.0}%";
        }
        else
        {
            KpiDailyAvgText.Text = WorkAnalyticsService.FormatHoursMinutes(r.RecommendedDailyAverageMinutes);
            KpiDailyAvgUnitText.Text = "/ 일";
            KpiDailyAvgText.Foreground = r.RecommendedDailyAverageMinutes > r.StandardDailyMinutes + 60
                ? BrushOf("#DC2626")
                : (r.RecommendedDailyAverageMinutes > r.StandardDailyMinutes + 15
                    ? BrushOf("#D97706")
                    : BrushOf(light ? "#09090B" : "#FAFAFA"));

            if (r.IsTodayActiveWorkingDay)
            {
                if (r.TodayRemainingRecommendedMinutes > 0.5)
                {
                    string eta = r.EstimatedClockOutToday.HasValue ? $" · 예상 퇴근 {r.EstimatedClockOutToday.Value:HH:mm}" : "";
                    KpiDailyAvgSub1.Text = $"오늘 남은 시간 {WorkAnalyticsService.FormatHoursMinutes(r.TodayRemainingRecommendedMinutes)}{eta}";
                }
                else
                {
                    KpiDailyAvgSub1.Text = "오늘 권장 몫 달성 완료";
                }

                KpiDailyAvgSub2.Text = r.RemainingWorkingDaysAfterToday > 0.01
                    ? $"지금 퇴근 시 {WorkAnalyticsService.FormatHoursMinutes(r.FutureDailyAverageIfClockOutNowMinutes)}/일"
                    : $"총 잔여 {WorkAnalyticsService.FormatHoursMinutes(r.RemainingTargetMinutes)}";
            }
            else
            {
                KpiDailyAvgSub1.Text = $"월 목표까지 {WorkAnalyticsService.FormatHoursMinutes(r.RemainingTargetMinutes)} 남음";
                KpiDailyAvgSub2.Text = r.RemainingWorkingDaysAfterToday > 0
                    ? $"잔여 {r.RemainingWorkingDaysAfterToday:0.#}일 균등"
                    : "남은 근무일 없음";
            }
        }

        // KPI 3: Selected / Current Week (shown only on Weekly tab)
        var activeWk = (WeeklyDetailPanel.Visibility == Visibility.Visible
            ? r.Weeks.FirstOrDefault(w => w.WeekIndex == _selectedWeekIndex)
            : null) ?? r.CurrentWeek;
        if (activeWk != null)
        {
            Kpi3Title.Text = activeWk.IsCurrentWeek ? "이번 주 근무" : $"{activeWk.Title} 근무";
            KpiWeekRangeText.Text = $"{activeWk.Title} ({activeWk.RangeLabel})";
            KpiWeeklyWorkedText.Text = WorkAnalyticsService.FormatHoursMinutes(activeWk.EffectiveWorkedMinutes);
            KpiWeeklyTargetText.Text = $"/ {activeWk.TargetMinutes / 60.0:0.#}h";
            KpiWeeklySubLeft.Text = activeWk.RemainingMinutes > 0.5
                ? $"주간 잔여 {WorkAnalyticsService.FormatHoursMinutes(activeWk.RemainingMinutes)}"
                : $"주간 달성 (+{WorkAnalyticsService.FormatHoursMinutes(activeWk.OvertimeMinutes)})";

            double capLeft = Math.Max(0.0, 52 * 60.0 - activeWk.EffectiveWorkedMinutes);
            KpiWeeklySubRight.Text = activeWk.HolidayOrOffDayCount > 0
                ? $"휴일·놀금 {activeWk.HolidayOrOffDayCount}일 반영"
                : $"52h까지 {capLeft / 60.0:0.#}h 여유";
        }

        // Sidebar Calendar Full List (No truncation — show every holiday, 놀금, and leave!)
        SideWorkingDaysText.Text = $"{r.TotalWorkingDays}일 근무";
        SidePublicHolCount.Text = $"{r.PublicHolidayCount}";
        SideCompanyHolCount.Text = $"{r.CompanyHolidayCount}";
        SideLeaveCount.Text = r.LeaveDaysCount % 1 == 0 ? $"{r.LeaveDaysCount:0}" : $"{r.LeaveDaysCount:0.#}";
        SideWorkGroupText.Text = $"{r.AttendanceSourceLabel} · 일 {r.StandardDailyMinutes / 60.0:0.#}h";

        SideHolidayListPanel.Children.Clear();
        if (r.HolidaysAndLeaves.Count == 0)
        {
            SideHolidayListPanel.Children.Add(new TextBlock
            {
                Text = "등록된 평일 휴일·놀금 없음",
                FontSize = 10.5,
                Foreground = BrushOf("#71717A")
            });
        }
        else
        {
            foreach (var h in r.HolidaysAndLeaves)
            {
                var row = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(5, 4.5, 5, 4.5),
                    Margin = new Thickness(0, 0, 0, 2),
                    Background = System.Windows.Media.Brushes.Transparent,
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                DateOnly captured = h.Date;
                row.MouseLeftButtonUp += (_, _) =>
                {
                    _selectedCalendarDate = captured;
                    TabCalendarRadio.IsChecked = true;
                };
                row.MouseEnter += (_, _) => row.Background = BrushOf(light ? "#F4F4F5" : "#18181B");
                row.MouseLeave += (_, _) => row.Background = System.Windows.Media.Brushes.Transparent;

                var dock = new DockPanel();
                var dot = new Ellipse
                {
                    Width = 5,
                    Height = 5,
                    Fill = BrushOf(GetSemanticDotColor(h.Kind, light)),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                dock.Children.Add(dot);

                var dateTxt = new TextBlock
                {
                    Text = $"{h.Date:MM/dd}({h.DayOfWeekKo})",
                    FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                    FontSize = 10.5,
                    Foreground = BrushOf("#71717A"),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                dock.Children.Add(dateTxt);

                var titleTxt = new TextBlock
                {
                    Text = h.Title,
                    FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                    FontSize = 11,
                    FontWeight = FontWeights.Medium,
                    Foreground = BrushOf(light ? "#18181B" : "#E4E4E7"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                };
                dock.Children.Add(titleTxt);

                row.Child = dock;
                SideHolidayListPanel.Children.Add(row);
            }
        }

        LegendRequiredText.Text = r.IsTargetAchieved
            ? "목표 달성 완료"
            : $"목표 추이 ({WorkAnalyticsService.FormatHoursMinutes(r.RecommendedDailyAverageMinutes)}/일)";
        LegendPaceText.Text = $"현재 페이스 ({r.ProjectedMonthEndAtCurrentPaceMinutes / 60.0:0.#}h)";
    }

    private void UpdateKpiProgressBars(MonthlyWorkReport r)
    {
        // Daily Avg Gauge Bar
        double dailyTrackW = KpiDailyAvgTrack.ActualWidth;
        if (dailyTrackW > 10)
        {
            if (r.IsTargetAchieved)
            {
                KpiDailyAvgFill.Width = dailyTrackW;
                KpiDailyAvgFill.Background = BrushOf("#10B981");
                KpiDailyAvgStdTick.Visibility = Visibility.Collapsed;
                KpiDailyAvgTrack.ToolTip = "월 목표 100% 달성";
            }
            else if (r.IsTodayActiveWorkingDay && r.TodayRemainingRecommendedMinutes > 0.5)
            {
                // Today's live progress toward today's recommended target
                double todayGoal = r.TodayWorkedMinutes + r.TodayRemainingRecommendedMinutes;
                double ratio = todayGoal > 0 ? Math.Clamp(r.TodayWorkedMinutes / todayGoal, 0.0, 1.0) : 0.0;
                KpiDailyAvgFill.Width = dailyTrackW * ratio;
                KpiDailyAvgFill.Background = BrushOf(r.RecommendedDailyAverageMinutes > r.StandardDailyMinutes + 60
                    ? "#DC2626"
                    : (r.RecommendedDailyAverageMinutes > r.StandardDailyMinutes + 15 ? "#D97706" : "#10B981"));
                KpiDailyAvgStdTick.Visibility = Visibility.Collapsed;
                KpiDailyAvgTrack.ToolTip = $"오늘 권장 목표 진행률 ({ratio * 100:0.0}% · {WorkAnalyticsService.FormatHoursMinutes(r.TodayWorkedMinutes)} / {WorkAnalyticsService.FormatHoursMinutes(todayGoal)})";
            }
            else
            {
                // Required daily average compared against daily standard (8h = 80% mark on 10h scale)
                double scaleMax = Math.Max(r.StandardDailyMinutes * 1.25, r.RecommendedDailyAverageMinutes);
                double ratio = scaleMax > 0 ? Math.Clamp(r.RecommendedDailyAverageMinutes / scaleMax, 0.0, 1.0) : 0.0;
                double stdTickRatio = scaleMax > 0 ? Math.Clamp(r.StandardDailyMinutes / scaleMax, 0.0, 1.0) : 0.8;

                KpiDailyAvgFill.Width = dailyTrackW * ratio;
                KpiDailyAvgFill.Background = BrushOf(r.RecommendedDailyAverageMinutes > r.StandardDailyMinutes + 60
                    ? "#DC2626"
                    : (r.RecommendedDailyAverageMinutes > r.StandardDailyMinutes + 15 ? "#D97706" : "#10B981"));
                KpiDailyAvgStdTick.Margin = new Thickness(Math.Max(0, dailyTrackW * stdTickRatio - 0.75), -2, 0, -2);
                KpiDailyAvgStdTick.Visibility = Visibility.Visible;
                KpiDailyAvgTrack.ToolTip = $"일일 기준({r.StandardDailyMinutes / 60.0:0.#}h) 대비 필요 평균";
            }
        }

        double trackW = KpiMonthlyTrack.ActualWidth;
        if (trackW > 10)
        {
            KpiMonthlyFill.Width = trackW * Math.Clamp(r.ProgressRatio, 0.0, 1.0);
            double idealRatio = r.MonthlyTargetMinutes > 0
                ? Math.Clamp(r.IdealCumulativeMinutesToToday / r.MonthlyTargetMinutes, 0.0, 1.0)
                : 0.0;
            KpiMonthlyIdealTick.Margin = new Thickness(Math.Max(0, trackW * idealRatio - 0.75), -2, 0, -2);
        }

        double weekTrackW = KpiWeeklyTrack.ActualWidth;
        var activeWk = (WeeklyDetailPanel.Visibility == Visibility.Visible
            ? r.Weeks.FirstOrDefault(w => w.WeekIndex == _selectedWeekIndex)
            : null) ?? r.CurrentWeek;
        if (weekTrackW > 10 && activeWk != null)
        {
            KpiWeeklyFill.Width = weekTrackW * Math.Clamp(activeWk.ProgressRatio, 0.0, 1.0);
        }
    }

    private static PathGeometry BuildSmoothSplineGeometry(IReadOnlyList<System.Windows.Point> pts, bool closeToBaseline = false, double baselineY = 0)
    {
        var geom = new PathGeometry();
        if (pts.Count == 0) return geom;

        var fig = new PathFigure
        {
            StartPoint = closeToBaseline ? new System.Windows.Point(pts[0].X, baselineY) : pts[0],
            IsClosed = closeToBaseline,
            IsFilled = closeToBaseline
        };

        if (closeToBaseline)
        {
            fig.Segments.Add(new LineSegment(pts[0], false));
        }

        if (pts.Count == 1)
        {
            if (closeToBaseline)
                fig.Segments.Add(new LineSegment(new System.Windows.Point(pts[0].X, baselineY), false));
            geom.Figures.Add(fig);
            return geom;
        }

        const double tension = 0.22;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var p0 = i > 0 ? pts[i - 1] : pts[i];
            var p1 = pts[i];
            var p2 = pts[i + 1];
            var p3 = i + 2 < pts.Count ? pts[i + 2] : p2;

            double dy1 = (p2.Y - p0.Y) * tension;
            double dy2 = (p3.Y - p1.Y) * tension;
            if (Math.Abs(p2.Y - p1.Y) < 0.5)
            {
                dy1 = 0;
                dy2 = 0;
            }

            var cp1 = new System.Windows.Point(
                p1.X + (p2.X - p0.X) * tension,
                Math.Clamp(p1.Y + dy1, Math.Min(p1.Y, p2.Y), Math.Max(p1.Y, p2.Y)));
            var cp2 = new System.Windows.Point(
                p2.X - (p3.X - p1.X) * tension,
                Math.Clamp(p2.Y - dy2, Math.Min(p1.Y, p2.Y), Math.Max(p1.Y, p2.Y)));

            fig.Segments.Add(new BezierSegment(cp1, cp2, p2, !closeToBaseline));
        }

        if (closeToBaseline)
        {
            fig.Segments.Add(new LineSegment(new System.Windows.Point(pts[^1].X, baselineY), false));
        }

        geom.Figures.Add(fig);
        return geom;
    }

    // =========================================================================
    // CHART 1: EDITORIAL MONOCHROME + DEEP EMERALD TREND CHART (ZERO-FLICKER)
    // =========================================================================
    private void RenderTrendChart(MonthlyWorkReport r)
    {
        TrendChartCanvas.Children.Clear();
        _trendHitPoints.Clear();
        _lastTrendHoverIdx = -1;
        _trendCrosshairLine = null;
        _trendHoverHalo = null;
        _trendHoverDot = null;
        TrendTooltipBorder.Visibility = Visibility.Collapsed;

        double w = TrendChartCanvas.ActualWidth;
        double h = TrendChartCanvas.ActualHeight;
        if (w < 120 || h < 80 || r.Days.Count == 0) return;

        bool light = _settingsService.IsEffectiveLightTheme();
        double padL = 42, padR = 18, padT = 16, padB = 24;
        double plotW = Math.Max(40, w - padL - padR);
        double plotH = Math.Max(40, h - padT - padB);
        _trendPlotLeft = padL;
        _trendPlotRight = padL + plotW;

        int n = r.Days.Count;
        double[] cumStandard = new double[n];
        double[] cumActual = new double[n];
        double[] cumRequired = new double[n];
        double[] cumPace = new double[n];

        double runStd = 0, runAct = 0, runReq = 0, runPace = 0;
        int todayIdx = -1;

        for (int i = 0; i < n; i++)
        {
            var d = r.Days[i];
            if (d.IsToday) todayIdx = i;

            runStd += d.StandardTargetMinutes;
            cumStandard[i] = runStd;

            if (!d.IsFuture)
            {
                runAct += d.EffectiveWorkedMinutes;
                cumActual[i] = runAct;
                runReq = runAct;
                runPace = runAct;
                cumRequired[i] = runReq;
                cumPace[i] = runPace;
            }
            else
            {
                cumActual[i] = double.NaN;
                double leaveAdd = d.Kind switch { WorkDayKind.FullLeave => r.StandardDailyMinutes, WorkDayKind.HalfLeave => r.StandardDailyMinutes * 0.5, WorkDayKind.QuarterLeave => r.StandardDailyMinutes * 0.25, _ => 0.0 };
                double workFactor = d.Kind switch { WorkDayKind.FullLeave => 0.0, WorkDayKind.HalfLeave => 0.5, WorkDayKind.QuarterLeave => 0.75, WorkDayKind.Weekend or WorkDayKind.PublicHoliday or WorkDayKind.CompanyHoliday => 0.0, _ => 1.0 };

                if (i == todayIdx + 1 && r.IsTodayActiveWorkingDay)
                {
                    runReq += r.TodayRemainingRecommendedMinutes;
                    runPace += Math.Max(0.0, r.HistoricalDailyAverageMinutes - r.TodayWorkedMinutes);
                }

                runReq += leaveAdd + (r.RecommendedDailyAverageMinutes * workFactor);
                runPace += leaveAdd + (r.HistoricalDailyAverageMinutes * workFactor);
                cumRequired[i] = runReq;
                cumPace[i] = runPace;
            }
        }

        double maxMinutes = Math.Max(
            Math.Max(r.MonthlyTargetMinutes * 1.1, 480.0),
            Math.Max(
                cumActual.Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max() * 1.12,
                Math.Max(cumRequired[^1], cumPace[^1]) * 1.08));
        double maxHoursCeil = Math.Ceiling(maxMinutes / 60.0 / 20.0) * 20.0;
        double maxYMin = Math.Max(40.0, maxHoursCeil) * 60.0;

        double MapX(int idx) => n <= 1 ? padL : padL + (plotW * idx / (n - 1));
        double MapY(double mins) => padT + plotH - (Math.Clamp(mins, 0, maxYMin) / maxYMin * plotH);

        // 1. Ultra-subtle monochrome holiday / 놀금 markers (NO loud pastel vertical stripes!)
        double stepX = n > 1 ? plotW / (n - 1) : plotW;
        for (int i = 0; i < n; i++)
        {
            var d = r.Days[i];
            if (d.Kind is not (WorkDayKind.CompanyHoliday or WorkDayKind.PublicHoliday)) continue;

            double cx = MapX(i);
            double bandW = Math.Max(6, stepX * 0.65);
            var band = new System.Windows.Shapes.Rectangle
            {
                Width = bandW,
                Height = plotH,
                Fill = BrushOf(light ? "#0A09090B" : "#0BFFFFFF"),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(band, Math.Clamp(cx - bandW / 2, padL, padL + plotW - bandW));
            Canvas.SetTop(band, padT);
            TrendChartCanvas.Children.Add(band);

            var dot = new Ellipse
            {
                Width = 4.5,
                Height = 4.5,
                Fill = BrushOf(d.Kind == WorkDayKind.CompanyHoliday ? "#D97706" : "#DC2626"),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(dot, cx - 2.25);
            Canvas.SetTop(dot, padT + 4);
            TrendChartCanvas.Children.Add(dot);
        }

        // 2. Quiet horizontal hairlines
        SolidColorBrush gridBrush = BrushOf(light ? "#ECECEF" : "#1C1C20");
        SolidColorBrush axisFg = BrushOf(light ? "#71717A" : "#71717A");
        for (int s = 0; s <= 4; s++)
        {
            double valMin = maxYMin * s / 4.0;
            double y = MapY(valMin);

            TrendChartCanvas.Children.Add(new Line
            {
                X1 = padL,
                X2 = padL + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1,
                IsHitTestVisible = false
            });

            var lbl = new TextBlock
            {
                Text = $"{valMin / 60.0:0}h",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 10,
                Foreground = axisFg,
                Width = 34,
                TextAlignment = TextAlignment.Right,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(lbl, 0);
            Canvas.SetTop(lbl, y - 6.5);
            TrendChartCanvas.Children.Add(lbl);
        }

        // Monthly target hairline
        double targetY = MapY(r.MonthlyTargetMinutes);
        TrendChartCanvas.Children.Add(new Line
        {
            X1 = padL,
            X2 = padL + plotW,
            Y1 = targetY,
            Y2 = targetY,
            Stroke = BrushOf(light ? "#A1A1AA" : "#3F3F46"),
            StrokeThickness = 1,
            StrokeDashArray = [3, 4],
            IsHitTestVisible = false
        });

        var targetTag = new TextBlock
        {
            Text = $"월 목표 {r.MonthlyTargetMinutes / 60.0:0.#}h",
            FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
            FontSize = 9.5,
            FontWeight = FontWeights.Medium,
            Foreground = BrushOf(light ? "#52525B" : "#A1A1AA"),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(targetTag, padL + 6);
        Canvas.SetTop(targetTag, Math.Max(padT, targetY - 14));
        TrendChartCanvas.Children.Add(targetTag);

        // 3. Standard reference line (quiet zinc)
        var stdPts = Enumerable.Range(0, n).Select(i => new System.Windows.Point(MapX(i), MapY(cumStandard[i]))).ToList();
        TrendChartCanvas.Children.Add(new Path
        {
            Data = BuildSmoothSplineGeometry(stdPts),
            Stroke = BrushOf(light ? "#D4D4D8" : "#34343B"),
            StrokeThickness = 1.2,
            StrokeDashArray = [3, 4],
            IsHitTestVisible = false
        });

        // 4. Actual Cumulative Smooth Area + Line (Deep Emerald #10B981)
        int lastActualIdx = -1;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsNaN(cumActual[i])) lastActualIdx = i;
        }

        if (lastActualIdx >= 0)
        {
            var actPts = new List<System.Windows.Point>();
            for (int i = 0; i <= lastActualIdx; i++)
                actPts.Add(new System.Windows.Point(MapX(i), MapY(cumActual[i])));

            var areaGrad = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(0, 1)
            };
            areaGrad.GradientStops.Add(new GradientStop(ColorOf(light ? "#1F10B981" : "#2210B981"), 0.0));
            areaGrad.GradientStops.Add(new GradientStop(ColorOf("#0010B981"), 1.0));

            TrendChartCanvas.Children.Add(new Path
            {
                Data = BuildSmoothSplineGeometry(actPts, closeToBaseline: true, baselineY: padT + plotH),
                Fill = areaGrad,
                IsHitTestVisible = false
            });

            TrendChartCanvas.Children.Add(new Path
            {
                Data = BuildSmoothSplineGeometry(actPts),
                Stroke = BrushOf("#10B981"),
                StrokeThickness = 2.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false
            });
        }

        // 5. Future Forecast Lines (Crisp Stark White/Charcoal dashed + Muted Zinc pace!)
        if (lastActualIdx >= 0 && lastActualIdx < n - 1)
        {
            var reqPts = new List<System.Windows.Point>();
            var pacePts = new List<System.Windows.Point>();
            for (int i = lastActualIdx; i < n; i++)
            {
                reqPts.Add(new System.Windows.Point(MapX(i), MapY(cumRequired[i])));
                pacePts.Add(new System.Windows.Point(MapX(i), MapY(cumPace[i])));
            }

            TrendChartCanvas.Children.Add(new Path
            {
                Data = BuildSmoothSplineGeometry(pacePts),
                Stroke = BrushOf(light ? "#A1A1AA" : "#71717A"),
                StrokeThickness = 1.3,
                StrokeDashArray = [2, 3],
                IsHitTestVisible = false
            });

            TrendChartCanvas.Children.Add(new Path
            {
                Data = BuildSmoothSplineGeometry(reqPts),
                Stroke = BrushOf(light ? "#18181B" : "#E4E4E7"),
                StrokeThickness = 2.0,
                StrokeDashArray = [5, 3],
                IsHitTestVisible = false
            });

            var endDot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = BrushOf(light ? "#18181B" : "#FAFAFA"),
                Stroke = BrushOf(light ? "#FFFFFF" : "#111113"),
                StrokeThickness = 1.5,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(endDot, reqPts[^1].X - 3);
            Canvas.SetTop(endDot, reqPts[^1].Y - 3);
            TrendChartCanvas.Children.Add(endDot);
        }

        // 6. TODAY anchor dot
        if (todayIdx >= 0 && !double.IsNaN(cumActual[todayIdx]))
        {
            double tx = MapX(todayIdx);
            double ty = MapY(cumActual[todayIdx]);

            TrendChartCanvas.Children.Add(new Line
            {
                X1 = tx,
                X2 = tx,
                Y1 = padT,
                Y2 = padT + plotH,
                Stroke = BrushOf("#3A10B981"),
                StrokeThickness = 1,
                StrokeDashArray = [2, 3],
                IsHitTestVisible = false
            });

            var halo = new Ellipse { Width = 14, Height = 14, Fill = BrushOf("#2810B981"), IsHitTestVisible = false };
            Canvas.SetLeft(halo, tx - 7);
            Canvas.SetTop(halo, ty - 7);
            TrendChartCanvas.Children.Add(halo);

            var core = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = BrushOf("#10B981"),
                Stroke = BrushOf(light ? "#FFFFFF" : "#111113"),
                StrokeThickness = 2,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(core, tx - 3.5);
            Canvas.SetTop(core, ty - 3.5);
            TrendChartCanvas.Children.Add(core);
        }

        // 7. X-Axis Ticks + Hit Points
        for (int i = 0; i < n; i++)
        {
            int dayNum = r.Days[i].Date.Day;
            if (dayNum == 1 || dayNum == n || dayNum % 5 == 0 || r.Days[i].IsToday)
            {
                double x = MapX(i);
                var tickLbl = new TextBlock
                {
                    Text = r.Days[i].IsToday ? "오늘" : $"{dayNum}일",
                    FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                    FontSize = 10,
                    FontWeight = r.Days[i].IsToday ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = r.Days[i].IsToday ? BrushOf(light ? "#09090B" : "#FAFAFA") : axisFg,
                    IsHitTestVisible = false
                };
                tickLbl.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(tickLbl, Math.Clamp(x - tickLbl.DesiredSize.Width / 2, padL - 6, w - tickLbl.DesiredSize.Width - 2));
                Canvas.SetTop(tickLbl, padT + plotH + 6);
                TrendChartCanvas.Children.Add(tickLbl);
            }

            _trendHitPoints.Add(new TrendHitPoint(
                i,
                MapX(i),
                double.IsNaN(cumActual[i]) ? double.NaN : MapY(cumActual[i]),
                MapY(cumRequired[i]),
                MapY(cumStandard[i]),
                r.Days[i],
                cumActual[i],
                cumStandard[i],
                cumRequired[i],
                cumPace[i]));
        }

        // Hover crosshair elements
        _trendCrosshairLine = new Line
        {
            Y1 = padT,
            Y2 = padT + plotH,
            Stroke = BrushOf(light ? "#A1A1AA" : "#52525B"),
            StrokeThickness = 1,
            StrokeDashArray = [2, 2],
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        TrendChartCanvas.Children.Add(_trendCrosshairLine);

        _trendHoverHalo = new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = BrushOf("#2410B981"),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        TrendChartCanvas.Children.Add(_trendHoverHalo);

        _trendHoverDot = new Ellipse
        {
            Width = 7.5,
            Height = 7.5,
            Fill = BrushOf("#10B981"),
            Stroke = BrushOf(light ? "#FFFFFF" : "#111113"),
            StrokeThickness = 2,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        TrendChartCanvas.Children.Add(_trendHoverDot);
    }

    private void OnTrendChartMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_trendHitPoints.Count == 0 || _trendCrosshairLine == null || _trendHoverDot == null || _trendHoverHalo == null)
            return;

        var pos = e.GetPosition(TrendChartCanvas);
        if (pos.X < _trendPlotLeft - 14 || pos.X > _trendPlotRight + 14)
        {
            if (_lastTrendHoverIdx != -1) HideTrendTooltip();
            return;
        }

        int n = _trendHitPoints.Count;
        double ratio = Math.Clamp((pos.X - _trendPlotLeft) / Math.Max(1.0, _trendPlotRight - _trendPlotLeft), 0.0, 1.0);
        int idx = Math.Clamp((int)Math.Round(ratio * (n - 1)), 0, n - 1);

        if (idx == _lastTrendHoverIdx)
            return;

        _lastTrendHoverIdx = idx;
        var pt = _trendHitPoints[idx];
        bool isFuture = pt.Day.IsFuture;
        double dotY = isFuture ? pt.RequiredY : pt.ActualY;

        _trendCrosshairLine.X1 = pt.X;
        _trendCrosshairLine.X2 = pt.X;
        _trendCrosshairLine.Visibility = Visibility.Visible;

        string accent = isFuture ? "#E4E4E7" : "#10B981";
        _trendHoverHalo.Fill = BrushOf(isFuture ? "#24E4E7EB" : "#2410B981");
        Canvas.SetLeft(_trendHoverHalo, pt.X - 7);
        Canvas.SetTop(_trendHoverHalo, dotY - 7);
        _trendHoverHalo.Visibility = Visibility.Visible;

        _trendHoverDot.Fill = BrushOf(accent);
        Canvas.SetLeft(_trendHoverDot, pt.X - 3.75);
        Canvas.SetTop(_trendHoverDot, dotY - 3.75);
        _trendHoverDot.Visibility = Visibility.Visible;

        string badge = pt.Day.Kind == WorkDayKind.Workday ? "" : $" · {pt.Day.KindBadgeText}";
        TrendTooltipDate.Text = $"{pt.Day.Date:MM월 dd일} ({pt.Day.DayOfWeekKo}){badge}";

        if (!isFuture)
        {
            double delta = pt.CumulativeActual - pt.CumulativeStandard;
            TrendTooltipLine1.Text = $"누적 {WorkAnalyticsService.FormatHoursMinutes(pt.CumulativeActual)}  (당일 {WorkAnalyticsService.FormatHoursMinutes(pt.Day.EffectiveWorkedMinutes)})";
            TrendTooltipLine1.Foreground = BrushOf("#10B981");
            TrendTooltipLine2.Text = $"표준 {WorkAnalyticsService.FormatHoursMinutes(pt.CumulativeStandard)} · 차이 {WorkAnalyticsService.FormatHoursMinutes(delta, signed: true)}";
        }
        else
        {
            TrendTooltipLine1.Text = $"목표 추이 {WorkAnalyticsService.FormatHoursMinutes(pt.CumulativeRequired)}";
            TrendTooltipLine1.Foreground = BrushOf("#FAFAFA");
            TrendTooltipLine2.Text = $"현재 페이스 {WorkAnalyticsService.FormatHoursMinutes(pt.CumulativeCurrentPace)} · 표준 {WorkAnalyticsService.FormatHoursMinutes(pt.CumulativeStandard)}";
        }

        TrendTooltipBorder.Visibility = Visibility.Visible;
        TrendTooltipBorder.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double tipW = TrendTooltipBorder.DesiredSize.Width;
        double tipH = TrendTooltipBorder.DesiredSize.Height;

        double left = pt.X + 14;
        if (left + tipW > TrendChartCanvas.ActualWidth - 6)
            left = Math.Max(6, pt.X - tipW - 14);
        double top = Math.Clamp(dotY - tipH / 2, 6, Math.Max(6, TrendChartCanvas.ActualHeight - tipH - 6));

        TrendTooltipTransform.X = left;
        TrendTooltipTransform.Y = top;
    }

    private void OnTrendChartMouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => HideTrendTooltip();

    private void HideTrendTooltip()
    {
        _lastTrendHoverIdx = -1;
        if (_trendCrosshairLine != null) _trendCrosshairLine.Visibility = Visibility.Collapsed;
        if (_trendHoverHalo != null) _trendHoverHalo.Visibility = Visibility.Collapsed;
        if (_trendHoverDot != null) _trendHoverDot.Visibility = Visibility.Collapsed;
        TrendTooltipBorder.Visibility = Visibility.Collapsed;
    }

    // =========================================================================
    // CHART 2: CRISP PRO DAILY BAR CHART (ZERO-FLICKER HOVER)
    // =========================================================================
    private void RenderDailyBarsChart(MonthlyWorkReport r)
    {
        DailyBarsCanvas.Children.Clear();
        _dailyBarHits.Clear();
        _lastDailyHoverIdx = -1;
        _dailyHoverBand = null;
        DailyTooltipBorder.Visibility = Visibility.Collapsed;

        double w = DailyBarsCanvas.ActualWidth;
        double h = DailyBarsCanvas.ActualHeight;
        if (w < 120 || h < 70 || r.Days.Count == 0) return;

        bool light = _settingsService.IsEffectiveLightTheme();
        double padL = 32, padR = 8, padT = 12, padB = 20;
        double plotW = Math.Max(40, w - padL - padR);
        double plotH = Math.Max(40, h - padT - padB);
        _dailyPlotLeft = padL;
        _dailyPlotRight = padL + plotW;

        double maxDayMin = Math.Max(
            Math.Max(r.StandardDailyMinutes * 1.45, r.RecommendedDailyAverageMinutes * 1.2),
            r.Days.Max(d => d.EffectiveWorkedMinutes) * 1.12);
        double maxHoursCeil = Math.Ceiling(maxDayMin / 60.0 / 2.0) * 2.0;
        double maxYMin = Math.Max(10.0, maxHoursCeil) * 60.0;

        double MapY(double mins) => padT + plotH - (Math.Clamp(mins, 0, maxYMin) / maxYMin * plotH);

        SolidColorBrush gridBrush = BrushOf(light ? "#ECECEF" : "#1C1C20");
        SolidColorBrush axisFg = BrushOf("#71717A");

        int n = r.Days.Count;
        double slotW = plotW / n;
        _dailyHoverBand = new System.Windows.Shapes.Rectangle
        {
            Width = Math.Max(6, slotW - 1),
            Height = plotH,
            RadiusX = 3,
            RadiusY = 3,
            Fill = BrushOf(light ? "#0E09090B" : "#10FFFFFF"),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        Canvas.SetTop(_dailyHoverBand, padT);
        DailyBarsCanvas.Children.Add(_dailyHoverBand);

        for (int hr = 0; hr <= (int)maxHoursCeil; hr += 4)
        {
            double y = MapY(hr * 60.0);
            DailyBarsCanvas.Children.Add(new Line
            {
                X1 = padL,
                X2 = padL + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1,
                IsHitTestVisible = false
            });
            var lbl = new TextBlock
            {
                Text = $"{hr}h",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 9.5,
                Foreground = axisFg,
                Width = 26,
                TextAlignment = TextAlignment.Right,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(lbl, 0);
            Canvas.SetTop(lbl, y - 6);
            DailyBarsCanvas.Children.Add(lbl);
        }

        // Standard 8h hairline
        double stdY = MapY(r.StandardDailyMinutes);
        DailyBarsCanvas.Children.Add(new Line
        {
            X1 = padL,
            X2 = padL + plotW,
            Y1 = stdY,
            Y2 = stdY,
            Stroke = BrushOf(light ? "#A1A1AA" : "#3F3F46"),
            StrokeThickness = 1,
            StrokeDashArray = [3, 3],
            IsHitTestVisible = false
        });

        // Required daily avg line (crisp white/charcoal)
        if (!r.IsTargetAchieved && r.RecommendedDailyAverageMinutes > 1)
        {
            double reqY = MapY(r.RecommendedDailyAverageMinutes);
            DailyBarsCanvas.Children.Add(new Line
            {
                X1 = padL,
                X2 = padL + plotW,
                Y1 = reqY,
                Y2 = reqY,
                Stroke = BrushOf(light ? "#18181B" : "#D4D4D8"),
                StrokeThickness = 1,
                StrokeDashArray = [2, 3],
                Opacity = 0.75,
                IsHitTestVisible = false
            });
        }

        double barW = Math.Clamp(slotW * 0.62, 4.0, 16.0);

        for (int i = 0; i < n; i++)
        {
            var d = r.Days[i];
            double x = padL + i * slotW + (slotW - barW) / 2.0;
            double projectedMin = 0.0;
            double topY = padT + plotH - 14;

            if (d.IsNonWorkingHoliday)
            {
                if (d.Kind is WorkDayKind.CompanyHoliday or WorkDayKind.PublicHoliday)
                {
                    var holDot = new Border
                    {
                        Width = barW,
                        Height = 4,
                        CornerRadius = new CornerRadius(1.5),
                        Background = BrushOf(d.Kind == WorkDayKind.CompanyHoliday ? "#D97706" : "#DC2626"),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(holDot, x);
                    Canvas.SetTop(holDot, padT + plotH - 4);
                    DailyBarsCanvas.Children.Add(holDot);
                }
            }
            else if (!d.IsFuture)
            {
                double totalMin = d.EffectiveWorkedMinutes;
                if (totalMin > 0)
                {
                    double barH = Math.Max(3.0, (Math.Min(totalMin, maxYMin) / maxYMin) * plotH);
                    topY = padT + plotH - barH;

                    string barHex = d.CreditedLeaveMinutes > 0 && d.ActualWorkedMinutes <= 0
                        ? "#3B82F6"
                        : d.IsToday
                            ? "#10B981"
                            : totalMin >= r.StandardDailyMinutes - 5
                                ? "#10B981"
                                : (light ? "#52525B" : "#52525B");

                    var rect = new Border
                    {
                        Width = barW,
                        Height = barH,
                        CornerRadius = new CornerRadius(2.5, 2.5, 0, 0),
                        Background = BrushOf(barHex),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(rect, x);
                    Canvas.SetTop(rect, topY);
                    DailyBarsCanvas.Children.Add(rect);
                }

                if (d.IsToday && r.IsTodayActiveWorkingDay && r.TodayRemainingRecommendedMinutes > 2)
                {
                    projectedMin = r.TodayRemainingRecommendedMinutes;
                    double combY = MapY(d.EffectiveWorkedMinutes + projectedMin);
                    double curY = MapY(d.EffectiveWorkedMinutes);
                    double addH = Math.Max(2, curY - combY);
                    topY = combY;
                    var addRect = new Border
                    {
                        Width = barW,
                        Height = addH,
                        CornerRadius = new CornerRadius(2.5, 2.5, 0, 0),
                        Background = BrushOf(light ? "#1818181B" : "#18FAFAFA"),
                        BorderBrush = BrushOf(light ? "#52525B" : "#A1A1AA"),
                        BorderThickness = new Thickness(1, 1, 1, 0),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(addRect, x);
                    Canvas.SetTop(addRect, combY);
                    DailyBarsCanvas.Children.Add(addRect);
                }
            }
            else
            {
                double leaveCredit = d.Kind switch { WorkDayKind.FullLeave => r.StandardDailyMinutes, WorkDayKind.HalfLeave => r.StandardDailyMinutes * 0.5, WorkDayKind.QuarterLeave => r.StandardDailyMinutes * 0.25, _ => 0.0 };
                double workFactor = d.Kind switch { WorkDayKind.FullLeave => 0.0, WorkDayKind.HalfLeave => 0.5, WorkDayKind.QuarterLeave => 0.75, _ => 1.0 };
                projectedMin = leaveCredit + (r.RecommendedDailyAverageMinutes * workFactor);

                if (projectedMin > 1)
                {
                    double barH = Math.Max(3.0, (Math.Min(projectedMin, maxYMin) / maxYMin) * plotH);
                    topY = padT + plotH - barH;
                    var futRect = new Border
                    {
                        Width = barW,
                        Height = barH,
                        CornerRadius = new CornerRadius(2.5, 2.5, 0, 0),
                        Background = BrushOf(light ? "#1218181B" : "#14FAFAFA"),
                        BorderBrush = BrushOf(light ? "#71717A" : "#71717A"),
                        BorderThickness = new Thickness(1),
                        IsHitTestVisible = false
                    };
                    Canvas.SetLeft(futRect, x);
                    Canvas.SetTop(futRect, topY);
                    DailyBarsCanvas.Children.Add(futRect);
                }
            }

            if (d.Date.Day == 1 || d.Date.Day == n || d.Date.Day % 5 == 0 || d.IsToday)
            {
                var lbl = new TextBlock
                {
                    Text = d.IsToday ? "오늘" : $"{d.Date.Day}",
                    FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                    FontSize = 9.5,
                    FontWeight = d.IsToday ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = d.IsToday ? BrushOf(light ? "#09090B" : "#FAFAFA") : axisFg,
                    IsHitTestVisible = false
                };
                lbl.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(lbl, x + barW / 2 - lbl.DesiredSize.Width / 2);
                Canvas.SetTop(lbl, padT + plotH + 4);
                DailyBarsCanvas.Children.Add(lbl);
            }

            _dailyBarHits.Add(new DailyBarHitRect(
                i,
                padL + i * slotW + slotW / 2.0,
                topY,
                new Rect(padL + i * slotW, padT, slotW, plotH),
                d,
                projectedMin));
        }
    }

    private void OnDailyBarsMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dailyBarHits.Count == 0 || _dailyHoverBand == null) return;

        var pos = e.GetPosition(DailyBarsCanvas);
        if (pos.X < _dailyPlotLeft - 4 || pos.X > _dailyPlotRight + 4)
        {
            if (_lastDailyHoverIdx != -1) HideDailyTooltip();
            return;
        }

        int n = _dailyBarHits.Count;
        double slotW = (_dailyPlotRight - _dailyPlotLeft) / n;
        int idx = Math.Clamp((int)Math.Floor((pos.X - _dailyPlotLeft) / Math.Max(1.0, slotW)), 0, n - 1);

        if (idx == _lastDailyHoverIdx)
            return;

        _lastDailyHoverIdx = idx;
        var hit = _dailyBarHits[idx];
        var d = hit.Day;

        Canvas.SetLeft(_dailyHoverBand, hit.Bounds.Left + 0.5);
        _dailyHoverBand.Visibility = Visibility.Visible;

        string badge = d.Kind == WorkDayKind.Workday ? "" : $" · {d.KindBadgeText}";
        DailyTooltipDate.Text = $"{d.Date:MM월 dd일} ({d.DayOfWeekKo}){badge}";

        if (d.IsNonWorkingHoliday)
        {
            DailyTooltipLine1.Text = d.Kind == WorkDayKind.Weekend ? "주말 (비근무)" : $"휴일 · {d.KindBadgeText}";
            DailyTooltipLine1.Foreground = BrushOf("#E4E4E7");
            DailyTooltipLine2.Text = "소정근로시간 제외 (0h)";
        }
        else if (!d.IsFuture)
        {
            DailyTooltipLine1.Text = $"인정 {WorkAnalyticsService.FormatHoursMinutes(d.EffectiveWorkedMinutes)}" +
                                     (d.CreditedLeaveMinutes > 0 ? $" (휴가 {d.CreditedLeaveMinutes / 60.0:0.#}h)" : "");
            DailyTooltipLine1.Foreground = BrushOf("#10B981");
            string inOut = (!string.IsNullOrWhiteSpace(d.ClockInText) || !string.IsNullOrWhiteSpace(d.ClockOutText))
                ? $"{d.ClockInText ?? "--:--"} ~ {d.ClockOutText ?? (d.IsToday ? "진행중" : "--:--")}"
                : "출퇴근 기록 없음";
            DailyTooltipLine2.Text = inOut + (d.IsToday && hit.ProjectedMinutes > 1
                ? $" · 남은 {WorkAnalyticsService.FormatHoursMinutes(hit.ProjectedMinutes)}"
                : "");
        }
        else
        {
            DailyTooltipLine1.Text = $"예정 목표 {WorkAnalyticsService.FormatHoursMinutes(hit.ProjectedMinutes)}";
            DailyTooltipLine1.Foreground = BrushOf("#FAFAFA");
            DailyTooltipLine2.Text = d.Kind == WorkDayKind.Workday ? "앞으로 하루 평균 기준" : $"일정: {d.KindBadgeText}";
        }

        DailyTooltipBorder.Visibility = Visibility.Visible;
        DailyTooltipBorder.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        double tipW = DailyTooltipBorder.DesiredSize.Width;
        double tipH = DailyTooltipBorder.DesiredSize.Height;

        double left = hit.Bounds.Right + 8;
        if (left + tipW > DailyBarsCanvas.ActualWidth - 4)
            left = Math.Max(4, hit.Bounds.Left - tipW - 8);
        double top = Math.Clamp(hit.TopY - tipH / 2, 4, Math.Max(4, DailyBarsCanvas.ActualHeight - tipH - 6));

        DailyTooltipTransform.X = left;
        DailyTooltipTransform.Y = top;
    }

    private void OnDailyBarsMouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => HideDailyTooltip();

    private void HideDailyTooltip()
    {
        _lastDailyHoverIdx = -1;
        if (_dailyHoverBand != null) _dailyHoverBand.Visibility = Visibility.Collapsed;
        DailyTooltipBorder.Visibility = Visibility.Collapsed;
    }

    // =========================================================================
    // OVERVIEW RIGHT: MONOCHROME LINEAR-STYLE WEEKLY BREAKDOWN
    // =========================================================================
    private void RenderWeeklyBreakdownList(MonthlyWorkReport r)
    {
        WeeklyBreakdownRowsPanel.Children.Clear();
        bool light = _settingsService.IsEffectiveLightTheme();

        foreach (var wk in r.Weeks)
        {
            var rowBorder = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 4),
                Background = wk.IsCurrentWeek
                    ? BrushOf(light ? "#F4F4F5" : "#18181B")
                    : System.Windows.Media.Brushes.Transparent,
                BorderBrush = wk.IsCurrentWeek
                    ? BrushOf(light ? "#D4D4D8" : "#2E2E35")
                    : System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            int capturedWeekIndex = wk.WeekIndex;
            rowBorder.MouseLeftButtonUp += (_, _) =>
            {
                _selectedWeekIndex = capturedWeekIndex;
                TabWeeklyRadio.IsChecked = true;
            };
            rowBorder.MouseEnter += (_, _) =>
            {
                if (!wk.IsCurrentWeek)
                    rowBorder.Background = BrushOf(light ? "#F4F4F5" : "#161619");
            };
            rowBorder.MouseLeave += (_, _) =>
            {
                if (!wk.IsCurrentWeek)
                    rowBorder.Background = System.Windows.Media.Brushes.Transparent;
            };

            var stack = new StackPanel();
            var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var leftStack = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            leftStack.Children.Add(new TextBlock
            {
                Text = wk.Title,
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(light ? "#09090B" : "#FAFAFA")
            });
            leftStack.Children.Add(new TextBlock
            {
                Text = $" {wk.RangeLabel}",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 10.5,
                Foreground = BrushOf("#71717A"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            });

            if (wk.IsCurrentWeek)
            {
                leftStack.Children.Add(new Border
                {
                    Background = BrushOf(light ? "#09090B" : "#FAFAFA"),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    Child = new TextBlock { Text = "이번 주", FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(light ? "#FAFAFA" : "#09090B") }
                });
            }
            else if (wk.HolidayOrOffDayCount > 0)
            {
                leftStack.Children.Add(new Border
                {
                    Background = BrushOf(light ? "#F4F4F5" : "#222226"),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    Child = new TextBlock { Text = $"휴일 {wk.HolidayOrOffDayCount}", FontSize = 9, FontWeight = FontWeights.Medium, Foreground = BrushOf("#A1A1AA") }
                });
            }
            topDock.Children.Add(leftStack);

            string rightVal = wk.IsFutureWeek
                ? $"예정 {WorkAnalyticsService.FormatHoursMinutes(wk.ProjectedTotalMinutes)} / {wk.TargetMinutes / 60.0:0.#}h"
                : $"{WorkAnalyticsService.FormatHoursMinutes(wk.EffectiveWorkedMinutes)} / {wk.TargetMinutes / 60.0:0.#}h";
            var rightTxt = new TextBlock
            {
                Text = rightVal,
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = wk.IsFutureWeek ? BrushOf("#71717A") : BrushOf(light ? "#09090B" : "#E4E4E7"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(rightTxt, Dock.Right);
            topDock.Children.Add(rightTxt);
            stack.Children.Add(topDock);

            var barGrid = new Grid { Height = 4 };
            barGrid.Children.Add(new Border { Background = BrushOf(light ? "#E4E4E7" : "#222226"), CornerRadius = new CornerRadius(2) });

            double denom = Math.Max(wk.TargetMinutes, Math.Max(wk.EffectiveWorkedMinutes, wk.ProjectedTotalMinutes));
            if (denom > 0)
            {
                double projRatio = Math.Clamp(wk.ProjectedTotalMinutes / denom, 0.0, 1.0);
                double actRatio = Math.Clamp(wk.EffectiveWorkedMinutes / denom, 0.0, 1.0);

                var projFill = new Grid();
                projFill.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(projRatio, GridUnitType.Star) });
                projFill.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, 1.0 - projRatio), GridUnitType.Star) });
                var pBar = new Border { Background = BrushOf(light ? "#D4D4D8" : "#3F3F46"), CornerRadius = new CornerRadius(2) };
                Grid.SetColumn(pBar, 0);
                projFill.Children.Add(pBar);
                barGrid.Children.Add(projFill);

                if (actRatio > 0.001)
                {
                    var actFill = new Grid();
                    actFill.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(actRatio, GridUnitType.Star) });
                    actFill.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, 1.0 - actRatio), GridUnitType.Star) });
                    var aBar = new Border
                    {
                        Background = BrushOf(wk.EffectiveWorkedMinutes >= wk.TargetMinutes - 5 ? "#10B981" : (light ? "#18181B" : "#D4D4D8")),
                        CornerRadius = new CornerRadius(2)
                    };
                    Grid.SetColumn(aBar, 0);
                    actFill.Children.Add(aBar);
                    barGrid.Children.Add(actFill);
                }
            }

            stack.Children.Add(barGrid);
            rowBorder.Child = stack;
            WeeklyBreakdownRowsPanel.Children.Add(rowBorder);
        }
    }

    // =========================================================================
    // TAB 2: WEEKLY DETAIL VIEW
    // =========================================================================
    private void RenderWeeklyDetailView(MonthlyWorkReport r)
    {
        bool light = _settingsService.IsEffectiveLightTheme();
        WeekSelectorButtonsPanel.Children.Clear();

        foreach (var wk in r.Weeks)
        {
            bool selected = wk.WeekIndex == _selectedWeekIndex;
            var btn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("QuietBtn"),
                Content = wk.IsCurrentWeek ? $"{wk.Title} · 이번 주" : $"{wk.Title} ({wk.RangeLabel})",
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(11, 5, 11, 5),
                Background = selected ? BrushOf(light ? "#09090B" : "#FAFAFA") : System.Windows.Media.Brushes.Transparent,
                Foreground = selected ? BrushOf(light ? "#FAFAFA" : "#09090B") : BrushOf(light ? "#52525B" : "#A1A1AA"),
                BorderBrush = selected ? BrushOf(light ? "#09090B" : "#FAFAFA") : BrushOf(light ? "#E4E4E7" : "#27272A")
            };
            int idx = wk.WeekIndex;
            btn.Click += (_, _) =>
            {
                _selectedWeekIndex = idx;
                RenderKpiAndSidebar(r);
                RenderWeeklyDetailView(r);
            };
            WeekSelectorButtonsPanel.Children.Add(btn);
        }

        var activeWeek = r.Weeks.FirstOrDefault(w => w.WeekIndex == _selectedWeekIndex) ?? r.Weeks.FirstOrDefault();
        if (activeWeek == null) return;

        SelectedWeekSummaryText.Text =
            $"{activeWeek.Title} {WorkAnalyticsService.FormatHoursMinutes(activeWeek.EffectiveWorkedMinutes)} / {activeWeek.TargetMinutes / 60.0:0.#}h  (예상 {WorkAnalyticsService.FormatHoursMinutes(activeWeek.ProjectedTotalMinutes)})";
        WeeklyChartTitleText.Text = $"{activeWeek.Title} 일별 근무 현황 ({activeWeek.RangeLabel})";

        RenderWeeklyDetailChart(r, activeWeek);
        RenderWeeklyDetailTable(r, activeWeek);
    }

    private void RenderWeeklyDetailChart(MonthlyWorkReport r, WeeklyWorkSummary wk)
    {
        WeeklyDetailCanvas.Children.Clear();
        double w = WeeklyDetailCanvas.ActualWidth;
        double h = WeeklyDetailCanvas.ActualHeight;
        if (w < 120 || h < 70 || wk.Days.Count == 0) return;

        bool light = _settingsService.IsEffectiveLightTheme();
        double padL = 38, padR = 16, padT = 20, padB = 32;
        double plotW = Math.Max(40, w - padL - padR);
        double plotH = Math.Max(40, h - padT - padB);

        double maxMin = Math.Max(
            Math.Max(r.StandardDailyMinutes * 1.45, r.RecommendedDailyAverageMinutes * 1.2),
            wk.Days.Max(d => d.EffectiveWorkedMinutes) * 1.15);
        double maxHours = Math.Ceiling(maxMin / 60.0 / 2.0) * 2.0;
        double maxYMin = Math.Max(10.0, maxHours) * 60.0;

        double MapY(double mins) => padT + plotH - (Math.Clamp(mins, 0, maxYMin) / maxYMin * plotH);

        SolidColorBrush gridBrush = BrushOf(light ? "#ECECEF" : "#1C1C20");
        SolidColorBrush axisFg = BrushOf("#71717A");

        for (int hr = 0; hr <= (int)maxHours; hr += 2)
        {
            double y = MapY(hr * 60.0);
            WeeklyDetailCanvas.Children.Add(new Line
            {
                X1 = padL,
                X2 = padL + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1,
                IsHitTestVisible = false
            });
            var lbl = new TextBlock
            {
                Text = $"{hr}h",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 10,
                Foreground = axisFg,
                Width = 30,
                TextAlignment = TextAlignment.Right,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(lbl, 0);
            Canvas.SetTop(lbl, y - 6);
            WeeklyDetailCanvas.Children.Add(lbl);
        }

        double stdY = MapY(r.StandardDailyMinutes);
        WeeklyDetailCanvas.Children.Add(new Line
        {
            X1 = padL,
            X2 = padL + plotW,
            Y1 = stdY,
            Y2 = stdY,
            Stroke = BrushOf(light ? "#A1A1AA" : "#3F3F46"),
            StrokeThickness = 1,
            StrokeDashArray = [3, 4],
            IsHitTestVisible = false
        });

        int count = wk.Days.Count;
        double slotW = plotW / count;
        double barW = Math.Clamp(slotW * 0.36, 22.0, 52.0);

        for (int i = 0; i < count; i++)
        {
            var d = wk.Days[i];
            double cx = padL + i * slotW + slotW / 2.0;
            double leftX = cx - barW / 2.0;

            double valueMin = d.EffectiveWorkedMinutes;
            bool isProjected = false;
            if (d.IsFuture && d.IsStandardWorkday)
            {
                double leaveCredit = d.Kind switch { WorkDayKind.FullLeave => r.StandardDailyMinutes, WorkDayKind.HalfLeave => r.StandardDailyMinutes * 0.5, WorkDayKind.QuarterLeave => r.StandardDailyMinutes * 0.25, _ => 0.0 };
                double factor = d.Kind switch { WorkDayKind.FullLeave => 0.0, WorkDayKind.HalfLeave => 0.5, WorkDayKind.QuarterLeave => 0.75, _ => 1.0 };
                valueMin = leaveCredit + r.RecommendedDailyAverageMinutes * factor;
                isProjected = true;
            }

            if (valueMin > 0.5)
            {
                double barH = Math.Max(4, (Math.Min(valueMin, maxYMin) / maxYMin) * plotH);
                double topY = padT + plotH - barH;

                var bar = new Border
                {
                    Width = barW,
                    Height = barH,
                    CornerRadius = new CornerRadius(4, 4, 0, 0),
                    Background = isProjected
                        ? BrushOf(light ? "#1218181B" : "#14FAFAFA")
                        : BrushOf(d.CreditedLeaveMinutes > 0 && d.ActualWorkedMinutes <= 0
                            ? "#3B82F6"
                            : (d.IsToday || valueMin >= r.StandardDailyMinutes - 5 ? "#10B981" : (light ? "#52525B" : "#52525B"))),
                    BorderBrush = isProjected ? BrushOf("#71717A") : System.Windows.Media.Brushes.Transparent,
                    BorderThickness = isProjected ? new Thickness(1) : new Thickness(0),
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(bar, leftX);
                Canvas.SetTop(bar, topY);
                WeeklyDetailCanvas.Children.Add(bar);

                var valTxt = new TextBlock
                {
                    Text = isProjected ? $"예정 {WorkAnalyticsService.FormatHoursMinutes(valueMin)}" : WorkAnalyticsService.FormatHoursMinutes(valueMin),
                    FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = isProjected ? BrushOf("#A1A1AA") : BrushOf(light ? "#09090B" : "#FAFAFA"),
                    IsHitTestVisible = false
                };
                valTxt.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(valTxt, cx - valTxt.DesiredSize.Width / 2);
                Canvas.SetTop(valTxt, Math.Max(2, topY - 17));
                WeeklyDetailCanvas.Children.Add(valTxt);
            }
            else if (d.IsNonWorkingHoliday)
            {
                var holPill = CreateSemanticPill(d.Kind, d.KindBadgeText, light);
                holPill.IsHitTestVisible = false;
                holPill.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(holPill, cx - holPill.DesiredSize.Width / 2);
                Canvas.SetTop(holPill, padT + plotH - holPill.DesiredSize.Height - 6);
                WeeklyDetailCanvas.Children.Add(holPill);
            }

            var xLbl = new TextBlock
            {
                Text = d.IsToday ? $"{d.Date:MM/dd} (오늘)" : $"{d.Date:MM/dd} ({d.DayOfWeekKo})",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 11,
                FontWeight = d.IsToday ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = d.IsToday
                    ? BrushOf(light ? "#09090B" : "#FAFAFA")
                    : (d.Date.DayOfWeek == DayOfWeek.Sunday || d.Kind == WorkDayKind.PublicHoliday ? BrushOf("#DC2626") : axisFg),
                IsHitTestVisible = false
            };
            xLbl.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(xLbl, cx - xLbl.DesiredSize.Width / 2);
            Canvas.SetTop(xLbl, padT + plotH + 8);
            WeeklyDetailCanvas.Children.Add(xLbl);
        }
    }

    private void RenderWeeklyDetailTable(MonthlyWorkReport r, WeeklyWorkSummary wk)
    {
        WeeklyDetailRowsPanel.Children.Clear();
        bool light = _settingsService.IsEffectiveLightTheme();

        foreach (var d in wk.Days)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(0, 0, 0, 2),
                Background = d.IsToday ? BrushOf(light ? "#F4F4F5" : "#18181B") : System.Windows.Media.Brushes.Transparent,
                BorderBrush = BrushOf(light ? "#F4F4F5" : "#1C1C20"),
                BorderThickness = new Thickness(0, 0, 0, 1)
            };

            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(85) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(85) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dateTxt = new TextBlock
            {
                Text = $"{d.Date:MM월 dd일} ({d.DayOfWeekKo})",
                FontSize = 12,
                FontWeight = d.IsToday ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = d.IsToday ? BrushOf(light ? "#09090B" : "#FAFAFA") : BrushOf(light ? "#18181B" : "#E4E4E7"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(dateTxt, 0);
            g.Children.Add(dateTxt);

            var kindPill = CreateSemanticPill(d.Kind, d.KindBadgeText, light);
            kindPill.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
            kindPill.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(kindPill, 1);
            g.Children.Add(kindPill);

            var inTxt = new TextBlock
            {
                Text = d.ClockInText ?? "--:--",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 11.5,
                Foreground = BrushOf(light ? "#52525B" : "#A1A1AA"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(inTxt, 2);
            g.Children.Add(inTxt);

            var outTxt = new TextBlock
            {
                Text = d.ClockOutText ?? (d.IsToday && r.IsTodayActiveWorkingDay ? "근무중" : "--:--"),
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 11.5,
                Foreground = d.IsToday && r.IsTodayActiveWorkingDay ? BrushOf("#10B981") : BrushOf(light ? "#52525B" : "#A1A1AA"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(outTxt, 3);
            g.Children.Add(outTxt);

            var workTxt = new TextBlock
            {
                Text = d.IsNonWorkingHoliday || d.IsFuture ? "-" : WorkAnalyticsService.FormatHoursMinutes(d.EffectiveWorkedMinutes),
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(light ? "#09090B" : "#FAFAFA"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(workTxt, 4);
            g.Children.Add(workTxt);

            string deltaStr, deltaColor;
            if (d.IsNonWorkingHoliday) { deltaStr = "비근무"; deltaColor = "#71717A"; }
            else if (d.IsFuture)
            {
                double factor = d.Kind switch { WorkDayKind.FullLeave => 0.0, WorkDayKind.HalfLeave => 0.5, WorkDayKind.QuarterLeave => 0.75, _ => 1.0 };
                deltaStr = factor <= 0 ? "휴가 예정" : $"예정 {WorkAnalyticsService.FormatHoursMinutes(r.RecommendedDailyAverageMinutes * factor)}";
                deltaColor = "#A1A1AA";
            }
            else if (d.IsToday && r.IsTodayActiveWorkingDay && r.TodayRemainingRecommendedMinutes > 0.5)
            {
                deltaStr = $"권장 잔여 {WorkAnalyticsService.FormatHoursMinutes(r.TodayRemainingRecommendedMinutes)}";
                deltaColor = "#10B981";
            }
            else
            {
                double diff = d.EffectiveWorkedMinutes - d.StandardTargetMinutes;
                deltaStr = WorkAnalyticsService.FormatHoursMinutes(diff, signed: true);
                deltaColor = diff >= -5 ? "#10B981" : "#D97706";
            }

            var deltaTxt = new TextBlock
            {
                Text = deltaStr,
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                Foreground = BrushOf(deltaColor),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(deltaTxt, 5);
            g.Children.Add(deltaTxt);

            row.Child = g;
            WeeklyDetailRowsPanel.Children.Add(row);
        }
    }

    // =========================================================================
    // TAB 3: MONOCHROME CALENDAR & HOLIDAY INSPECTOR
    // =========================================================================
    private void RenderCalendarTab(MonthlyWorkReport r)
    {
        CalendarCellsGrid.Children.Clear();
        bool light = _settingsService.IsEffectiveLightTheme();
        CalGridTitle.Text = $"{r.MonthTitle} 캘린더 · 근태";

        DateOnly firstDay = new(r.Year, r.Month, 1);
        int startOffset = (int)firstDay.DayOfWeek;
        int daysInMonth = r.Days.Count;

        for (int cellIdx = 0; cellIdx < 42; cellIdx++)
        {
            int dayIdx = cellIdx - startOffset;
            if (dayIdx < 0 || dayIdx >= daysInMonth)
            {
                CalendarCellsGrid.Children.Add(new Border
                {
                    Margin = new Thickness(2.5),
                    CornerRadius = new CornerRadius(7),
                    Background = BrushOf(light ? "#F4F4F5" : "#0D0D0F"),
                    Opacity = 0.5
                });
                continue;
            }

            var d = r.Days[dayIdx];
            bool isSelected = d.Date == _selectedCalendarDate;

            string cellBg = isSelected
                ? (light ? "#F4F4F5" : "#1C1C21")
                : d.IsToday
                    ? (light ? "#FAFAFA" : "#161619")
                    : (light ? "#FFFFFF" : "#121215");

            string cellBorder = isSelected
                ? (light ? "#09090B" : "#FAFAFA")
                : d.IsToday
                    ? "#10B981"
                    : (light ? "#E4E4E7" : "#222226");

            var cell = new Border
            {
                Margin = new Thickness(2.5),
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(7),
                Background = BrushOf(cellBg),
                BorderBrush = BrushOf(cellBorder),
                BorderThickness = new Thickness(isSelected || d.IsToday ? 1.3 : 1),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            DateOnly capturedDate = d.Date;
            cell.MouseLeftButtonUp += (_, _) =>
            {
                _selectedCalendarDate = capturedDate;
                RenderCalendarTab(r);
            };

            var content = new Grid();
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var topDock = new DockPanel();
            string dayNumColor = d.Date.DayOfWeek == DayOfWeek.Sunday || d.Kind == WorkDayKind.PublicHoliday
                ? "#DC2626"
                : d.Kind == WorkDayKind.CompanyHoliday
                    ? "#D97706"
                    : d.Date.DayOfWeek == DayOfWeek.Saturday ? "#71717A" : (light ? "#09090B" : "#E4E4E7");

            topDock.Children.Add(new TextBlock
            {
                Text = $"{d.Date.Day}",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 11.5,
                FontWeight = d.IsToday ? FontWeights.Bold : FontWeights.Medium,
                Foreground = BrushOf(dayNumColor)
            });

            if (d.IsToday || d.IsManualOverride)
            {
                var tag = new TextBlock
                {
                    Text = d.IsToday ? "오늘" : "보정",
                    FontSize = 9,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(d.IsToday ? "#10B981" : "#D97706"),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Right
                };
                DockPanel.SetDock(tag, Dock.Right);
                topDock.Children.Add(tag);
            }
            Grid.SetRow(topDock, 0);
            content.Children.Add(topDock);

            if (d.Kind is WorkDayKind.CompanyHoliday or WorkDayKind.PublicHoliday or WorkDayKind.FullLeave or WorkDayKind.HalfLeave or WorkDayKind.QuarterLeave)
            {
                var pill = CreateSemanticPill(d.Kind, d.KindBadgeText, light, compact: true);
                pill.Margin = new Thickness(0, 3, 0, 0);
                pill.VerticalAlignment = VerticalAlignment.Top;
                pill.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                Grid.SetRow(pill, 1);
                content.Children.Add(pill);
            }

            if (!d.IsNonWorkingHoliday)
            {
                if (!d.IsFuture && d.EffectiveWorkedMinutes > 0)
                {
                    var hrsTxt = new TextBlock
                    {
                        Text = WorkAnalyticsService.FormatHoursMinutes(d.EffectiveWorkedMinutes),
                        FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                        FontSize = 10,
                        FontWeight = FontWeights.Medium,
                        Foreground = BrushOf(d.EffectiveWorkedMinutes >= r.StandardDailyMinutes - 5 ? "#10B981" : "#A1A1AA")
                    };
                    Grid.SetRow(hrsTxt, 2);
                    content.Children.Add(hrsTxt);
                }
                else if (d.IsFuture && d.Kind != WorkDayKind.FullLeave && !r.IsTargetAchieved)
                {
                    double factor = d.Kind switch { WorkDayKind.HalfLeave => 0.5, WorkDayKind.QuarterLeave => 0.75, _ => 1.0 };
                    var projTxt = new TextBlock
                    {
                        Text = $"예정 {WorkAnalyticsService.FormatHoursMinutes(r.RecommendedDailyAverageMinutes * factor)}",
                        FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                        FontSize = 9.5,
                        Foreground = BrushOf("#71717A")
                    };
                    Grid.SetRow(projTxt, 2);
                    content.Children.Add(projTxt);
                }
            }

            cell.Child = content;
            CalendarCellsGrid.Children.Add(cell);
        }

        RenderDayInspector(r);
        RenderHolidayList(r);
    }

    private void RenderDayInspector(MonthlyWorkReport r)
    {
        var day = r.Days.FirstOrDefault(d => d.Date == _selectedCalendarDate) ?? r.Days.FirstOrDefault();
        if (day == null) return;

        bool light = _settingsService.IsEffectiveLightTheme();
        InspectorDateText.Text = $"{day.Date:yyyy년 MM월 dd일} ({day.DayOfWeekKo})";
        InspectorKindBadge.Background = BrushOf(light ? "#F4F4F5" : "#18181B");
        InspectorKindBadge.BorderBrush = BrushOf(light ? "#E4E4E7" : "#27272A");
        InspectorKindText.Text = day.KindBadgeText + (day.IsManualOverride ? " · 수동" : "");
        InspectorKindText.Foreground = BrushOf(GetSemanticDotColor(day.Kind, light));

        InspectorWorkSummary.Text = day.IsNonWorkingHoliday
            ? "비근무일 (소정근로시간 제외)"
            : $"출근 {day.ClockInText ?? "--:--"} · 퇴근 {day.ClockOutText ?? "--:--"} · 인정 {WorkAnalyticsService.FormatHoursMinutes(day.EffectiveWorkedMinutes)}";

        bool isFullSim = day.IsManualOverride && day.Kind == WorkDayKind.FullLeave;
        bool isHalfSim = day.IsManualOverride && day.Kind == WorkDayKind.HalfLeave;
        SimFullLeaveBtn.Background = isFullSim ? BrushOf(light ? "#09090B" : "#FAFAFA") : System.Windows.Media.Brushes.Transparent;
        SimFullLeaveBtn.Foreground = isFullSim ? BrushOf(light ? "#FAFAFA" : "#09090B") : BrushOf(light ? "#52525B" : "#A1A1AA");
        SimFullLeaveBtn.BorderBrush = isFullSim ? BrushOf(light ? "#09090B" : "#FAFAFA") : BrushOf(light ? "#E4E4E7" : "#27272A");

        SimHalfLeaveBtn.Background = isHalfSim ? BrushOf(light ? "#09090B" : "#FAFAFA") : System.Windows.Media.Brushes.Transparent;
        SimHalfLeaveBtn.Foreground = isHalfSim ? BrushOf(light ? "#FAFAFA" : "#09090B") : BrushOf(light ? "#52525B" : "#A1A1AA");
        SimHalfLeaveBtn.BorderBrush = isHalfSim ? BrushOf(light ? "#09090B" : "#FAFAFA") : BrushOf(light ? "#E4E4E7" : "#27272A");

        InspectorEventsList.Children.Clear();
        if (day.CalendarEvents.Count == 0)
        {
            InspectorEventsList.Children.Add(new TextBlock
            {
                Text = "해당 날짜의 다우오피스 일정이 없습니다.",
                FontSize = 11,
                Foreground = BrushOf("#71717A")
            });
        }
        else
        {
            foreach (var ev in day.CalendarEvents.Take(5))
            {
                string scopeTag = ev.CalendarScope switch { "holiday" => "공휴일", "company" => "전사", _ => "개인" };
                InspectorEventsList.Children.Add(new Border
                {
                    Background = BrushOf(light ? "#F4F4F5" : "#18181B"),
                    BorderBrush = BrushOf(light ? "#E4E4E7" : "#27272A"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 0, 4),
                    Child = new TextBlock
                    {
                        Text = $"[{scopeTag}] {ev.Title}",
                        FontSize = 11,
                        Foreground = BrushOf(light ? "#18181B" : "#E4E4E7"),
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                });
            }
        }
    }

    private void RenderHolidayList(MonthlyWorkReport r)
    {
        HolidayListItemsPanel.Children.Clear();
        HolidayListCountText.Text = $"{r.HolidaysAndLeaves.Count}건";
        bool light = _settingsService.IsEffectiveLightTheme();

        if (r.HolidaysAndLeaves.Count == 0)
        {
            HolidayListItemsPanel.Children.Add(new TextBlock
            {
                Text = "등록된 평일 공휴일·지정휴일(놀금)·휴가가 없습니다.\n캘린더에서 날짜를 클릭해 시뮬레이션할 수 있습니다.",
                FontSize = 11,
                Foreground = BrushOf("#71717A"),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var h in r.HolidaysAndLeaves)
        {
            var row = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(0, 0, 0, 4),
                Background = BrushOf(light ? "#F4F4F5" : "#161619"),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            DateOnly captured = h.Date;
            row.MouseLeftButtonUp += (_, _) =>
            {
                _selectedCalendarDate = captured;
                RenderCalendarTab(r);
            };

            var dock = new DockPanel();
            var left = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = $"{h.Date:MM/dd}({h.DayOfWeekKo})",
                FontFamily = (System.Windows.Media.FontFamily)FindResource("DashboardFont"),
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = BrushOf(light ? "#52525B" : "#A1A1AA"),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            left.Children.Add(CreateSemanticPill(h.Kind, h.Title, light));
            dock.Children.Add(left);

            row.Child = dock;
            HolidayListItemsPanel.Children.Add(row);
        }
    }

    // Crisp monochrome pill with tiny semantic dot (Vercel / Linear style — zero pastel blocks!)
    private static Border CreateSemanticPill(WorkDayKind kind, string label, bool light, bool compact = false)
    {
        var stack = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new Ellipse
        {
            Width = compact ? 4.5 : 5,
            Height = compact ? 4.5 : 5,
            Fill = BrushOf(GetSemanticDotColor(kind, light)),
            Margin = new Thickness(0, 0, compact ? 4 : 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = compact ? 9.5 : 10.5,
            FontWeight = FontWeights.Medium,
            Foreground = BrushOf(light ? "#18181B" : "#E4E4E7"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        return new Border
        {
            Background = BrushOf(light ? "#F4F4F5" : "#18181B"),
            BorderBrush = BrushOf(light ? "#E4E4E7" : "#27272A"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = compact ? new Thickness(5, 1.5, 5, 1.5) : new Thickness(7, 2, 7, 2),
            Child = stack
        };
    }

    private static string GetSemanticDotColor(WorkDayKind kind, bool light) => kind switch
    {
        WorkDayKind.CompanyHoliday => "#D97706",
        WorkDayKind.PublicHoliday => "#DC2626",
        WorkDayKind.FullLeave or WorkDayKind.HalfLeave or WorkDayKind.QuarterLeave => "#3B82F6",
        WorkDayKind.Weekend => "#71717A",
        _ => light ? "#059669" : "#10B981"
    };

    // =========================================================================
    // EVENT HANDLERS
    // =========================================================================
    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnViewTabChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        bool isWeekly = TabWeeklyRadio.IsChecked == true;
        OverviewPanel.Visibility = TabOverviewRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        WeeklyDetailPanel.Visibility = isWeekly ? Visibility.Visible : Visibility.Collapsed;
        CalendarPanel.Visibility = TabCalendarRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        // 월간 개요/캘린더에서는 이번 달 누적 근무만, 주간 분석에서는 이번 주 근무만 표시
        KpiCardMonthly.Visibility = isWeekly ? Visibility.Collapsed : Visibility.Visible;
        KpiCardWeekly.Visibility = isWeekly ? Visibility.Visible : Visibility.Collapsed;

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => RefreshDashboardUi());
    }

    private void OnChartCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_currentReport == null) return;
        if (ReferenceEquals(sender, TrendChartCanvas))
            RenderTrendChart(_currentReport);
        else if (ReferenceEquals(sender, DailyBarsCanvas))
            RenderDailyBarsChart(_currentReport);
        else if (ReferenceEquals(sender, WeeklyDetailCanvas) && WeeklyDetailPanel.Visibility == Visibility.Visible)
            RenderWeeklyDetailView(_currentReport);
    }

    private async void OnPrevMonthClick(object sender, RoutedEventArgs e)
    {
        var prev = new DateOnly(_viewYear, _viewMonth, 1).AddMonths(-1);
        _viewYear = prev.Year;
        _viewMonth = prev.Month;
        RefreshDashboardUi(autoSelectCurrentWeek: true);
        await TriggerMonthSyncAsync(isUserAction: true);
    }

    private async void OnNextMonthClick(object sender, RoutedEventArgs e)
    {
        var next = new DateOnly(_viewYear, _viewMonth, 1).AddMonths(1);
        _viewYear = next.Year;
        _viewMonth = next.Month;
        RefreshDashboardUi(autoSelectCurrentWeek: true);
        await TriggerMonthSyncAsync(isUserAction: true);
    }

    private async void OnJumpTodayClick(object sender, RoutedEventArgs e)
    {
        _viewYear = DateTime.Today.Year;
        _viewMonth = DateTime.Today.Month;
        _selectedCalendarDate = DateOnly.FromDateTime(DateTime.Today);
        RefreshDashboardUi(autoSelectCurrentWeek: true);
        await TriggerMonthSyncAsync(isUserAction: true);
    }

    private async void OnSyncNowClick(object sender, RoutedEventArgs e)
    {
        await TriggerMonthSyncAsync(isUserAction: true);
    }

    private void OnDayOverrideClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tag) return;

        var curDay = _currentReport?.Days.FirstOrDefault(d => d.Date == _selectedCalendarDate);
        switch (tag)
        {
            case "FULL_LEAVE":
                if (curDay is { IsManualOverride: true, Kind: WorkDayKind.FullLeave })
                    _analyticsService.SetManualDayOverride(_selectedCalendarDate, null);
                else
                    _analyticsService.SetManualDayOverride(_selectedCalendarDate, WorkDayKind.FullLeave, "연차");
                break;
            case "HALF_LEAVE":
                if (curDay is { IsManualOverride: true, Kind: WorkDayKind.HalfLeave })
                    _analyticsService.SetManualDayOverride(_selectedCalendarDate, null);
                else
                    _analyticsService.SetManualDayOverride(_selectedCalendarDate, WorkDayKind.HalfLeave, "반차");
                break;
        }
    }

    private void RestoreWindowBounds()
    {
        var s = _settingsService.Current;

        if (s.DashboardWidth.HasValue && s.DashboardHeight.HasValue)
        {
            Width = Math.Clamp(s.DashboardWidth.Value, MinWidth, 4096.0);
            Height = Math.Clamp(s.DashboardHeight.Value, MinHeight, 2560.0);
        }

        if (s.DashboardLeft.HasValue && s.DashboardTop.HasValue &&
            !double.IsNaN(s.DashboardLeft.Value) && !double.IsNaN(s.DashboardTop.Value))
        {
            Rect savedRect = new(s.DashboardLeft.Value, s.DashboardTop.Value, Width, Height);
            Rect virtualScreen = new(
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth,
                SystemParameters.VirtualScreenHeight);

            virtualScreen.Intersect(savedRect);
            if (!virtualScreen.IsEmpty && virtualScreen.Width >= 80 && virtualScreen.Height >= 60)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = s.DashboardLeft.Value;
                Top = s.DashboardTop.Value;
            }
        }
    }

    private void SaveWindowBounds()
    {
        bool isMaximized = WindowState == WindowState.Maximized;
        Rect bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        if (bounds.IsEmpty || double.IsNaN(bounds.Left) || double.IsNaN(bounds.Top) ||
            double.IsNaN(bounds.Width) || double.IsNaN(bounds.Height) ||
            bounds.Left < -10000 || bounds.Top < -10000 ||
            bounds.Width < 200 || bounds.Height < 200)
        {
            return;
        }

        _settingsService.SaveAndApply(s =>
        {
            s.DashboardLeft = Math.Round(bounds.Left, 1);
            s.DashboardTop = Math.Round(bounds.Top, 1);
            s.DashboardWidth = Math.Round(bounds.Width, 1);
            s.DashboardHeight = Math.Round(bounds.Height, 1);
            s.DashboardMaximized = isMaximized;
        });
    }

    private void OnClearSimulationsClick(object sender, RoutedEventArgs e)
    {
        _analyticsService.ClearManualOverridesForMonth(_viewYear, _viewMonth);
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}

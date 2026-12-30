using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WorkDot.Services;

namespace WorkDot;

public partial class MainWindow : Window
{
    private const double IdleSecondsBeforeShowingElapsed = 10.0;
    private const double LongPressHoldMs = 450.0;
    private const double TargetWorkHoursMinutes = 480.0; // 8시간 = 480분 기준 게이지

    private readonly AppSettingsService _settingsService;
    private readonly AutoUpdateService _autoUpdateService;
    private readonly Win32SnapService _snapService;
    private readonly DaouAttendanceService _attendanceService;
    private readonly WorkAnalyticsService _analyticsService;
    private readonly TaskbarTrayService _trayService;
    private readonly GlobalHotKeyService _hotKeyService;
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _longPressTimer;
    private readonly DispatcherTimer _idleTimer;
    private readonly DispatcherTimer _hoverCollapseTimer;

    private SettingsWindow? _settingsWindow;
    private DashboardWindow? _dashboardWindow;

    private bool _isPointerDown;
    private bool _hasMovedDuringDrag;
    private bool _isPressOnStatusIcon;
    private bool _isLongPressArmed;
    private bool _isCursorInsideDuringLongPress;
    private bool _isActionBusy;
    private DateTime _lastInteractionUtc = DateTime.UtcNow;
    private bool _isIdleElapsedVisible;
    private int _lastRenderedWorkedMinute = -1;
    private int _lastRenderedBreakMinute = -1;

    public MainWindow()
    {
        InitializeComponent();

        ShowInTaskbar = false;

        _settingsService = new AppSettingsService();
        _autoUpdateService = new AutoUpdateService(_settingsService);
        _snapService = new Win32SnapService(this);
        _attendanceService = new DaouAttendanceService();
        _analyticsService = new WorkAnalyticsService(_attendanceService, _settingsService);
        _trayService = new TaskbarTrayService();
        _hotKeyService = new GlobalHotKeyService();

        string ver = AppSettingsService.AppVersion;
        MenuVersionHeader.Header = $"WorkDot {ver}";

        _settingsService.SettingsChanged += s => Dispatcher.Invoke(() =>
        {
            ApplySettingsAndVisuals();
            _hotKeyService.Register(s.PortalHotKey);
        });
        _attendanceService.SnapshotChanged += _ => Dispatcher.Invoke(ApplySettingsAndVisuals);
        _attendanceService.BridgeConnectionChanged += _ => Dispatcher.Invoke(ApplySettingsAndVisuals);
        _analyticsService.DataChanged += () => Dispatcher.Invoke(ApplySettingsAndVisuals);

        WireTrayEvents();

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(45)
        };
        _pollTimer.Tick += async (_, _) => await _attendanceService.RefreshStatusAsync();

        // 상태 아이콘 롱프레스(꾹 누르기) 감지 타이머
        _longPressTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(LongPressHoldMs)
        };
        _longPressTimer.Tick += OnLongPressTimerTick;

        // 1초 주기로 위젯 비활성(10초 이상 미조작) 상태를 체크하여 (현재시간 - 출근시간, 휴게시간 제외) 표시를 갱신
        _idleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _idleTimer.Tick += OnIdleTimerTick;

        // 화면 경계에서 마우스 커서가 미세하게 흔들릴 때 확장/축소가 떨리지 않도록 디바운스 버퍼 적용
        _hoverCollapseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(180)
        };
        _hoverCollapseTimer.Tick += (_, _) =>
        {
            _hoverCollapseTimer.Stop();
            if (!_isPointerDown && !IsMouseOver && !OverlayContextMenu.IsOpen && !_isLongPressArmed && !_isActionBusy)
            {
                SetExpandedMode(false);
                ApplySettingsAndVisuals();
            }
        };

        Loaded += OnMainWindowLoaded;
        Closed += (_, _) =>
        {
            SaveCurrentWidgetPosition();
            _hoverCollapseTimer.Stop();
            _idleTimer.Stop();
            _pollTimer.Stop();
            _longPressTimer.Stop();
            _hotKeyService.Dispose();
            _autoUpdateService.Dispose();
            _analyticsService.Dispose();
            _attendanceService.Dispose();
            _trayService.Dispose();
            _snapService.Dispose();
            _settingsService.Dispose();
        };
    }

    private void WireTrayEvents()
    {
        _trayService.OpenPortalRequested += () => Dispatcher.Invoke(OpenPortalWindow);
        _trayService.ToggleOverlayVisibilityRequested += () => Dispatcher.Invoke(ToggleOverlayVisibility);
        _trayService.TrayContextMenuRequested += () => Dispatcher.Invoke(() =>
        {
            Activate();
            OverlayContextMenu.Placement = PlacementMode.MousePoint;
            OverlayContextMenu.IsOpen = true;
        });
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        RecordInteraction();
        ActionPanel.Visibility = Visibility.Collapsed;
        ApplySettingsAndVisuals();

        _snapService.Initialize();
        RestoreWidgetPositionOrSnapDefault();
        _idleTimer.Start();
        _autoUpdateService.StartBackgroundSchedule();

        _hotKeyService.Initialize(this, TogglePortalWindowFromHotKey);
        _hotKeyService.Register(_settingsService.Current.PortalHotKey);

        _pollTimer.Start();
        await _attendanceService.RefreshStatusAsync();
        _ = _analyticsService.SyncMonthAsync(DateTime.Today.Year, DateTime.Today.Month, isUserAction: false);
    }

    private void RecordInteraction()
    {
        _lastInteractionUtc = DateTime.UtcNow;
        if (_isIdleElapsedVisible)
        {
            _isIdleElapsedVisible = false;
            ApplySettingsAndVisuals();
        }
    }

    private void OnIdleTimerTick(object? sender, EventArgs e)
    {
        _attendanceService.CheckDateRollover();
        var snapshot = _attendanceService.CurrentSnapshot;
        DateTime now = DateTime.Now;
        bool isWorkingOrBreak = snapshot.Status == WorkStatusKind.Working || snapshot.Status == WorkStatusKind.Break;
        int currentWorkedMin = (int)(snapshot.GetWorkingElapsedSpanExcludingBreaks(now)?.TotalMinutes ?? -1);
        int currentBreakMin = isWorkingOrBreak ? (int)snapshot.GetUserBreakElapsedSpan(now).TotalMinutes : -1;
        bool minuteChanged = isWorkingOrBreak &&
            (currentWorkedMin != _lastRenderedWorkedMinute || currentBreakMin != _lastRenderedBreakMinute);

        if (_isPointerDown || IsMouseOver || OverlayContextMenu.IsOpen)
        {
            _lastInteractionUtc = DateTime.UtcNow;
            if (_isIdleElapsedVisible || minuteChanged)
            {
                _isIdleElapsedVisible = false;
                ApplySettingsAndVisuals();
            }
            return;
        }

        double idleSeconds = (DateTime.UtcNow - _lastInteractionUtc).TotalSeconds;
        bool shouldShowElapsed = idleSeconds >= IdleSecondsBeforeShowingElapsed && isWorkingOrBreak;

        if (shouldShowElapsed || _isIdleElapsedVisible || minuteChanged)
        {
            _isIdleElapsedVisible = shouldShowElapsed;
            ApplySettingsAndVisuals();
        }
    }

    private static string? FormatWorkingElapsedTime(AttendanceSnapshot snapshot)
    {
        return snapshot.GetWorkingElapsedExcludingBreaks(DateTime.Now);
    }

    private void ApplySettingsAndVisuals()
    {
        var settings = _settingsService.Current;
        var snapshot = _attendanceService.CurrentSnapshot;
        DateTime now = DateTime.Now;

        Topmost = settings.AlwaysOnTop;
        ShowInTaskbar = false;
        CapsuleBorder.Opacity = settings.WidgetOpacity;

        CapsuleScaleTransform.ScaleX = settings.WidgetScale;
        CapsuleScaleTransform.ScaleY = settings.WidgetScale;

        if (!string.IsNullOrWhiteSpace(settings.TimeFontFamily))
        {
            try
            {
                var timeFont = new System.Windows.Media.FontFamily(settings.TimeFontFamily);
                SubStatusText.FontFamily = timeFont;
                ValClockInText.FontFamily = timeFont;
                ValWorkText.FontFamily = timeFont;
                ValBreakText.FontFamily = timeFont;
                ValClockOutText.FontFamily = timeFont;
                ValMonthlyText.FontFamily = timeFont;
                ValDailyAvgText.FontFamily = timeFont;
            }
            catch
            {
                // Fallback
            }
        }

        double categoryFontSize = Math.Clamp(settings.CategoryFontSize, 7.0, 18.0);
        double timeFontSize = Math.Clamp(settings.TimeFontSize, 8.0, 22.0);
        HeaderClockInText.FontSize = categoryFontSize;
        HeaderWorkText.FontSize = categoryFontSize;
        HeaderBreakText.FontSize = categoryFontSize;
        HeaderClockOutText.FontSize = categoryFontSize;
        HeaderMonthlyText.FontSize = categoryFontSize;
        HeaderDailyAvgText.FontSize = categoryFontSize;
        SubStatusText.FontSize = timeFontSize;
        ValClockInText.FontSize = timeFontSize;
        ValWorkText.FontSize = timeFontSize;
        ValBreakText.FontSize = timeFontSize;
        ValClockOutText.FontSize = timeFontSize;
        ValMonthlyText.FontSize = timeFontSize;
        ValDailyAvgText.FontSize = timeFontSize;

        bool isLightTheme = _settingsService.IsEffectiveLightTheme();
        System.Windows.Media.Color iconFgColor;
        SolidColorBrush dividerBrush;
        SolidColorBrush headerMutedBrush;
        SolidColorBrush primaryTextBrush;
        SolidColorBrush offWorkGrayBrush;
        SolidColorBrush yellowBreakBrush;

        if (isLightTheme)
        {
            dividerBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E4E4E7"));
            headerMutedBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#71717A"));
            primaryTextBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#18181B"));
            offWorkGrayBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#71717A"));
            yellowBreakBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#D97706"));

            CapsuleBorder.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FFFFFF"));
            CapsuleBorder.BorderBrush = dividerBrush;
            ActionDivider.Background = dividerBrush;
            iconFgColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#52525B");
        }
        else
        {
            dividerBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#27272A"));
            headerMutedBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A1A1AA"));
            primaryTextBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FAFAFA"));
            offWorkGrayBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#71717A"));
            yellowBreakBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FBBF24"));

            CapsuleBorder.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#09090B"));
            CapsuleBorder.BorderBrush = dividerBrush;
            ActionDivider.Background = dividerBrush;
            iconFgColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A1A1AA");
        }

        DivWork.Background = dividerBrush;
        DivBreak.Background = dividerBrush;
        DivClockOut.Background = dividerBrush;
        DivMonthly.Background = dividerBrush;
        DivDailyAvg.Background = dividerBrush;

        ApplyGhostButtonTheme(iconFgColor);

        System.Windows.Media.Color greenGaugeColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981");
        System.Windows.Media.Color amberBreakColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F59E0B");
        System.Windows.Media.Color redFullColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444");
        System.Windows.Media.Color offWorkSlateColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#71717A");

        bool isWorking = snapshot.Status == WorkStatusKind.Working;
        bool isBreak = snapshot.Status == WorkStatusKind.Break;
        bool isWorkingOrBreak = isWorking || isBreak;

        TimeSpan? workedSpan = isWorkingOrBreak ? snapshot.GetWorkingElapsedSpanExcludingBreaks(now) : null;
        double workedMinutes = workedSpan?.TotalMinutes ?? 0.0;
        _lastRenderedWorkedMinute = isWorkingOrBreak ? (int)workedMinutes : -1;
        _lastRenderedBreakMinute = isWorkingOrBreak ? (int)snapshot.GetUserBreakElapsedSpan(now).TotalMinutes : -1;

        double gaugeRatio = isWorkingOrBreak ? Math.Clamp(workedMinutes / TargetWorkHoursMinutes, 0.0, 1.0) : 0.0;
        bool isFull8Hours = isWorkingOrBreak && workedMinutes >= TargetWorkHoursMinutes;

        // 근무중 8시간 미만: 초록(#10B981), 8시간 달성(꽉 참): 빨강(#EF4444), 휴게: 앰버(#F59E0B), 퇴근: 슬레이트(#71717A)
        System.Windows.Media.Color activeStatusColor = isBreak
            ? amberBreakColor
            : isWorking
                ? (isFull8Hours ? redFullColor : greenGaugeColor)
                : offWorkSlateColor;
        var activeBrush = new SolidColorBrush(activeStatusColor);

        bool isArmedHighlight = _isLongPressArmed && _isCursorInsideDuringLongPress;
        if (isArmedHighlight)
        {
            // 꾹 누르기 완료 시 목표 상태 색상으로 배지를 강조 표시 (근무중/휴게->퇴근 빨강, 퇴근->출근 초록)
            System.Windows.Media.Color readyColor = isWorkingOrBreak ? redFullColor : greenGaugeColor;
            StatusBadgeBorder.Background = new SolidColorBrush(readyColor);
            StatusBadgeBorder.BorderBrush = new SolidColorBrush(readyColor);
        }
        else
        {
            StatusBadgeBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(
                isLightTheme ? (byte)20 : (byte)24,
                activeStatusColor.R,
                activeStatusColor.G,
                activeStatusColor.B));
            StatusBadgeBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(
                isLightTheme ? (byte)65 : (byte)58,
                activeStatusColor.R,
                activeStatusColor.G,
                activeStatusColor.B));
        }

        UpdateClockGaugeVisuals(isWorking, isBreak, gaugeRatio, isFull8Hours, isLightTheme, isArmedHighlight);

        string? elapsedText = isWorkingOrBreak ? FormatWorkingElapsedTime(snapshot) : null;
        int pct = (int)Math.Round(gaugeRatio * 100);
        string stateTitle = snapshot.Status switch
        {
            WorkStatusKind.Break => "휴게",
            WorkStatusKind.Working => "근무중",
            WorkStatusKind.NeedsLogin => "로그인 필요",
            WorkStatusKind.Unknown => "연결 대기",
            _ => "퇴근"
        };
        bool isResume = snapshot.IsResumeWorkAvailable;
        string offWorkActionHint = isResume
            ? "더블클릭/길게 눌러 업무 복귀"
            : "더블클릭/길게 눌러 출근";
        string actionHint = snapshot.Status switch
        {
            WorkStatusKind.NeedsLogin => "더블클릭/길게 눌러 크롬에서 로그인",
            WorkStatusKind.Unknown => "우클릭 → 크롬 확장프로그램 설치 폴더 열기",
            WorkStatusKind.Break => "더블클릭: 근무중 전환 · 길게 눌러 퇴근",
            WorkStatusKind.Working => "더블클릭: 휴게 전환 · 길게 눌러 퇴근",
            _ => offWorkActionHint
        };
        var monthReport = _analyticsService.BuildMonthlyReport(now.Year, now.Month, now);
        string monthTipSummary = monthReport.IsTargetAchieved
            ? $"이번 달 {WorkAnalyticsService.FormatHoursMinutes(monthReport.TotalEffectiveWorkedMinutes)} / {monthReport.MonthlyTargetMinutes / 60.0:0.#}h (목표 달성!)"
            : $"이번 달 {WorkAnalyticsService.FormatHoursMinutes(monthReport.TotalEffectiveWorkedMinutes)} / {monthReport.MonthlyTargetMinutes / 60.0:0.#}h · 앞으로 일평균 {WorkAnalyticsService.FormatHoursMinutes(monthReport.RecommendedDailyAverageMinutes)}";
        DashboardIconButton.ToolTip = $"근무 대시보드 열기\n{monthTipSummary}";

        StatusBadgeBorder.ToolTip = isWorkingOrBreak && !string.IsNullOrWhiteSpace(elapsedText)
            ? $"{stateTitle} ({elapsedText} / 08:00 · {pct}%) · {snapshot.SubText}\n{monthTipSummary}\n({actionHint})"
            : $"{stateTitle} · {snapshot.SubText}\n{monthTipSummary}\n({actionHint})";

        // 2. 위젯 확장 모드 vs 기본(미니) 모드 표시 분기
        if (settings.WidgetExpandedMode)
        {
            if (_isActionBusy)
            {
                ExpandedSummaryPanel.Visibility = Visibility.Collapsed;
                SubStatusText.Text = "...";
                SubStatusText.Foreground = activeBrush;
                SubStatusText.Visibility = Visibility.Visible;
            }
            else if (snapshot.Status == WorkStatusKind.NeedsLogin)
            {
                ExpandedSummaryPanel.Visibility = Visibility.Collapsed;
                SubStatusText.Text = "로그인";
                SubStatusText.Foreground = new SolidColorBrush(redFullColor);
                SubStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                SubStatusText.Text = string.Empty;
                SubStatusText.Visibility = Visibility.Collapsed;

                bool showClockIn = settings.ShowClockInColumn;
                bool showWork = settings.ShowWorkColumn;
                bool showBreak = settings.ShowBreakColumn && (isWorkingOrBreak ? snapshot.HasUserBreak(now) : true);
                bool showClockOut = settings.ShowClockOutColumn && !isWorkingOrBreak;
                bool showMonthly = settings.ShowMonthlyColumn;
                bool showDailyAvg = settings.ShowDailyAvgColumn;
                bool showCategoryLabels = settings.ShowCategoryLabels;

                ColClockIn.Visibility = showClockIn ? Visibility.Visible : Visibility.Collapsed;
                HeaderClockInText.Visibility = (showClockIn && showCategoryLabels) ? Visibility.Visible : Visibility.Collapsed;

                ColWork.Visibility = showWork ? Visibility.Visible : Visibility.Collapsed;
                HeaderWorkText.Visibility = (showWork && showCategoryLabels) ? Visibility.Visible : Visibility.Collapsed;
                DivWork.Visibility = (showWork && showClockIn) ? Visibility.Visible : Visibility.Collapsed;

                ColBreakPanel.Visibility = showBreak ? Visibility.Visible : Visibility.Collapsed;
                HeaderBreakText.Visibility = (showBreak && showCategoryLabels) ? Visibility.Visible : Visibility.Collapsed;
                DivBreak.Visibility = (showBreak && (showClockIn || showWork)) ? Visibility.Visible : Visibility.Collapsed;

                ColClockOutPanel.Visibility = showClockOut ? Visibility.Visible : Visibility.Collapsed;
                HeaderClockOutText.Visibility = (showClockOut && showCategoryLabels) ? Visibility.Visible : Visibility.Collapsed;
                DivClockOut.Visibility = (showClockOut && (showClockIn || showWork || showBreak)) ? Visibility.Visible : Visibility.Collapsed;

                bool hasPrevBeforeMonthly = showClockIn || showWork || showBreak || showClockOut;
                ColMonthlyPanel.Visibility = showMonthly ? Visibility.Visible : Visibility.Collapsed;
                HeaderMonthlyText.Visibility = (showMonthly && showCategoryLabels) ? Visibility.Visible : Visibility.Collapsed;
                DivMonthly.Visibility = (showMonthly && hasPrevBeforeMonthly) ? Visibility.Visible : Visibility.Collapsed;

                ColDailyAvgPanel.Visibility = showDailyAvg ? Visibility.Visible : Visibility.Collapsed;
                HeaderDailyAvgText.Visibility = (showDailyAvg && showCategoryLabels) ? Visibility.Visible : Visibility.Collapsed;
                DivDailyAvg.Visibility = (showDailyAvg && (hasPrevBeforeMonthly || showMonthly)) ? Visibility.Visible : Visibility.Collapsed;

                bool anyVisible = hasPrevBeforeMonthly || showMonthly || showDailyAvg;
                ExpandedSummaryPanel.Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;

                if (showMonthly)
                {
                    HeaderMonthlyText.Foreground = headerMutedBrush;
                    ValMonthlyText.Text = WorkAnalyticsService.FormatCompactHm(monthReport.TotalEffectiveWorkedMinutes);
                    ValMonthlyText.Foreground = monthReport.IsTargetAchieved ? new SolidColorBrush(greenGaugeColor) : primaryTextBrush;
                }

                if (showDailyAvg)
                {
                    var cyanBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                        isLightTheme ? "#0891B2" : "#22D3EE"));
                    HeaderDailyAvgText.Foreground = monthReport.IsTargetAchieved ? new SolidColorBrush(greenGaugeColor) : cyanBrush;
                    ValDailyAvgText.Text = monthReport.IsTargetAchieved
                        ? "달성"
                        : WorkAnalyticsService.FormatCompactHm(monthReport.RecommendedDailyAverageMinutes);
                    ValDailyAvgText.Foreground = monthReport.IsTargetAchieved ? new SolidColorBrush(greenGaugeColor) : cyanBrush;
                }

                if (isWorkingOrBreak)
                {
                    // 출근중 (근무중 / 휴게): 출근 | 근무 (| 휴게 - 휴게는 노란색으로 표시)
                    HeaderClockInText.Foreground = headerMutedBrush;
                    ValClockInText.Text = AttendanceSnapshot.FormatClockTimeHm(snapshot.ClockInTimeText);
                    ValClockInText.Foreground = primaryTextBrush;

                    HeaderWorkText.Foreground = headerMutedBrush;
                    ValWorkText.Text = !string.IsNullOrWhiteSpace(elapsedText) ? elapsedText : "00:00";
                    ValWorkText.Foreground = isWorking ? activeBrush : primaryTextBrush;

                    if (showBreak)
                    {
                        HeaderBreakText.Foreground = yellowBreakBrush;
                        ValBreakText.Text = snapshot.GetUserBreakElapsedText(now);
                        ValBreakText.Foreground = yellowBreakBrush;
                    }
                }
                else
                {
                    // 퇴근했을 때 (출근 전 / 당일 퇴근 완료): 모든 항목을 회색으로 표시
                    bool hasRecordToday = snapshot.HasClockedInToday;
                    string? totalWorkedText = hasRecordToday ? snapshot.GetWorkingElapsedExcludingBreaks(now) : null;

                    HeaderClockInText.Foreground = offWorkGrayBrush;
                    ValClockInText.Text = hasRecordToday ? AttendanceSnapshot.FormatClockTimeHm(snapshot.ClockInTimeText) : "--:--";
                    ValClockInText.Foreground = offWorkGrayBrush;

                    HeaderWorkText.Foreground = offWorkGrayBrush;
                    ValWorkText.Text = !string.IsNullOrWhiteSpace(totalWorkedText) ? totalWorkedText : "--:--";
                    ValWorkText.Foreground = offWorkGrayBrush;

                    HeaderBreakText.Foreground = offWorkGrayBrush;
                    ValBreakText.Text = hasRecordToday ? snapshot.GetUserBreakElapsedText(now) : "--:--";
                    ValBreakText.Foreground = offWorkGrayBrush;

                    HeaderClockOutText.Foreground = offWorkGrayBrush;
                    ValClockOutText.Text = hasRecordToday ? AttendanceSnapshot.FormatClockTimeHm(snapshot.ClockOutTimeText) : "--:--";
                    ValClockOutText.Foreground = offWorkGrayBrush;
                }
            }
        }
        else
        {
            ExpandedSummaryPanel.Visibility = Visibility.Collapsed;

            // 기본 미니모드: 드래그 중에는 텍스트 숨김, 평소에는 10초 이상 미조작 시에만 근무중인 시간 표시
            if (_hasMovedDuringDrag)
            {
                SubStatusText.Text = string.Empty;
                SubStatusText.Visibility = Visibility.Collapsed;
            }
            else if (_isActionBusy)
            {
                SubStatusText.Text = "...";
                SubStatusText.Foreground = activeBrush;
                SubStatusText.Visibility = Visibility.Visible;
            }
            else if (snapshot.Status == WorkStatusKind.NeedsLogin)
            {
                SubStatusText.Text = "로그인";
                SubStatusText.Foreground = new SolidColorBrush(redFullColor);
                SubStatusText.Visibility = Visibility.Visible;
            }
            else if (_isIdleElapsedVisible && isWorkingOrBreak && !string.IsNullOrWhiteSpace(elapsedText))
            {
                SubStatusText.Text = elapsedText;
                SubStatusText.Foreground = activeBrush;
                SubStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                SubStatusText.Text = string.Empty;
                SubStatusText.Visibility = Visibility.Collapsed;
            }
        }

        ImageSource dynamicIcon = _trayService.UpdateTrayAndWindowIcon(snapshot, activeStatusColor);
        Icon = dynamicIcon;

        if (IsLoaded && !_isPointerDown)
        {
            UpdateLayout();
            _snapService.AlignToSnappedEdges();
        }
    }

    /// <summary>
    /// 앱 아이콘 시계 디자인을 기반으로 8시간 기준 초록 게이지(0~100%), 휴게(앰버 일시정지), 8시간 달성 시 빨간 게이지를 렌더링합니다.
    /// </summary>
    private void UpdateClockGaugeVisuals(
        bool isWorking,
        bool isBreak,
        double gaugeRatio,
        bool isFull8Hours,
        bool isLightTheme,
        bool isArmedHighlight)
    {
        const double cx = 9.0;
        const double cy = 9.0;
        const double r = 7.2;

        bool isWorkingOrBreak = isWorking || isBreak;

        if (isArmedHighlight)
        {
            var whiteBrush = System.Windows.Media.Brushes.White;
            ClockTrackRing.Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(95, 255, 255, 255));
            ClockFullRing.Visibility = Visibility.Visible;
            ClockFullRing.Stroke = whiteBrush;
            ClockGaugeArcPath.Visibility = Visibility.Collapsed;
            ClockHandsPath.Visibility = Visibility.Visible;
            ClockCenterPivot.Visibility = Visibility.Visible;
            ClockPauseBarsPath.Visibility = Visibility.Collapsed;
            ClockHandsPath.Stroke = whiteBrush;
            ClockCenterPivot.Fill = whiteBrush;

            System.Windows.Media.Color readyBg = isWorkingOrBreak
                ? (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444")
                : (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981");
            ClockTipCutout.Fill = new SolidColorBrush(readyBg);
            ClockTipDot.Fill = whiteBrush;
            PositionClockTipOrb(cx, cy, r, -42.0);
            return;
        }

        System.Windows.Media.Color cutoutColor = isLightTheme
            ? (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FFFFFF")
            : (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#09090B");
        ClockTipCutout.Fill = new SolidColorBrush(cutoutColor);

        if (!isWorkingOrBreak)
        {
            // 퇴근 상태: 비어 있는 트랙 링 + 슬레이트 바늘 및 도트
            ClockTrackRing.Stroke = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                isLightTheme ? "#D4D4D8" : "#3F3F46"));
            ClockFullRing.Visibility = Visibility.Collapsed;
            ClockGaugeArcPath.Visibility = Visibility.Collapsed;

            var mutedBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                isLightTheme ? "#71717A" : "#A1A1AA"));
            ClockHandsPath.Visibility = Visibility.Visible;
            ClockCenterPivot.Visibility = Visibility.Visible;
            ClockPauseBarsPath.Visibility = Visibility.Collapsed;
            ClockHandsPath.Stroke = mutedBrush;
            ClockCenterPivot.Fill = mutedBrush;
            ClockTipDot.Fill = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                isLightTheme ? "#A1A1AA" : "#52525B"));
            PositionClockTipOrb(cx, cy, r, -42.0);
            return;
        }

        ClockTrackRing.Stroke = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
            isLightTheme ? "#E4E4E7" : "#27272A"));

        if (isBreak)
        {
            // 휴게 상태: 시계 내부에 일시정지(||) 아이콘 표시, 앰버(#F59E0B) 게이지 표시
            var amberBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F59E0B"));
            var brightAmberBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FBBF24"));

            ClockHandsPath.Visibility = Visibility.Collapsed;
            ClockCenterPivot.Visibility = Visibility.Collapsed;
            ClockPauseBarsPath.Stroke = brightAmberBrush;
            ClockPauseBarsPath.Visibility = Visibility.Visible;

            if (isFull8Hours || gaugeRatio >= 0.995)
            {
                ClockFullRing.Stroke = amberBrush;
                ClockFullRing.Visibility = Visibility.Visible;
                ClockGaugeArcPath.Visibility = Visibility.Collapsed;
                ClockTipDot.Fill = brightAmberBrush;
                PositionClockTipOrb(cx, cy, r, -42.0);
            }
            else
            {
                ClockFullRing.Visibility = Visibility.Collapsed;
                ClockGaugeArcPath.Stroke = amberBrush;
                ClockGaugeArcPath.Visibility = Visibility.Visible;
                double endDeg = SetArcGeometry(cx, cy, r, gaugeRatio);
                ClockTipDot.Fill = brightAmberBrush;
                PositionClockTipOrb(cx, cy, r, endDeg);
            }
            return;
        }

        // 근무중 상태: 시계 바늘 표시 + 8시간 미만 초록 게이지(#10B981), 8시간 이상(꽉 참) 빨간 게이지(#EF4444)
        var handsBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
            isLightTheme ? "#18181B" : "#FAFAFA"));
        ClockHandsPath.Visibility = Visibility.Visible;
        ClockCenterPivot.Visibility = Visibility.Visible;
        ClockPauseBarsPath.Visibility = Visibility.Collapsed;
        ClockHandsPath.Stroke = handsBrush;
        ClockCenterPivot.Fill = handsBrush;

        if (isFull8Hours || gaugeRatio >= 0.995)
        {
            // 8시간 달성 시 빨간색 꽉 찬 게이지
            var redBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#EF4444"));
            var lightRedBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F87171"));
            ClockFullRing.Stroke = redBrush;
            ClockFullRing.Visibility = Visibility.Visible;
            ClockGaugeArcPath.Visibility = Visibility.Collapsed;
            ClockTipDot.Fill = lightRedBrush;
            PositionClockTipOrb(cx, cy, r, -42.0);
        }
        else
        {
            // 0 ~ 8시간 진행 중 초록색 게이지 (12시 방향 -90도에서 시계방향으로 채움)
            var greenBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981"));
            var brightGreenBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#34D399"));
            ClockFullRing.Visibility = Visibility.Collapsed;
            ClockGaugeArcPath.Stroke = greenBrush;
            ClockGaugeArcPath.Visibility = Visibility.Visible;

            double endDeg = SetArcGeometry(cx, cy, r, gaugeRatio);
            ClockTipDot.Fill = brightGreenBrush;
            PositionClockTipOrb(cx, cy, r, endDeg);
        }
    }

    private double SetArcGeometry(double cx, double cy, double r, double gaugeRatio)
    {
        double sweepDeg = Math.Clamp(gaugeRatio * 360.0, 22.0, 355.0);
        double startDeg = -90.0;
        double endDeg = startDeg + sweepDeg;

        double startRad = startDeg * Math.PI / 180.0;
        double endRad = endDeg * Math.PI / 180.0;

        System.Windows.Point startPt = new(cx + Math.Cos(startRad) * r, cy + Math.Sin(startRad) * r);
        System.Windows.Point endPt = new(cx + Math.Cos(endRad) * r, cy + Math.Sin(endRad) * r);

        var figure = new PathFigure
        {
            StartPoint = startPt,
            IsClosed = false,
            IsFilled = false
        };
        figure.Segments.Add(new ArcSegment(
            endPt,
            new System.Windows.Size(r, r),
            0.0,
            isLargeArc: sweepDeg > 180.0,
            SweepDirection.Clockwise,
            isStroked: true));

        var geom = new PathGeometry();
        geom.Figures.Add(figure);
        ClockGaugeArcPath.Data = geom;
        return endDeg;
    }

    private void PositionClockTipOrb(double cx, double cy, double r, double angleDeg)
    {
        double rad = angleDeg * Math.PI / 180.0;
        double tipX = cx + Math.Cos(rad) * r;
        double tipY = cy + Math.Sin(rad) * r;

        Canvas.SetLeft(ClockTipCutout, tipX - ClockTipCutout.Width / 2.0);
        Canvas.SetTop(ClockTipCutout, tipY - ClockTipCutout.Height / 2.0);
        Canvas.SetLeft(ClockTipDot, tipX - ClockTipDot.Width / 2.0);
        Canvas.SetTop(ClockTipDot, tipY - ClockTipDot.Height / 2.0);
    }

    private void ToggleOverlayVisibility()
    {
        if (Visibility == Visibility.Visible)
        {
            Visibility = Visibility.Hidden;
        }
        else
        {
            EnsureOverlayVisible();
        }
    }

    private void EnsureOverlayVisible()
    {
        if (Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
        }
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }

    private void ApplyGhostButtonTheme(System.Windows.Media.Color fg)
    {
        var fgBrush = new SolidColorBrush(fg);
        DashboardIconButton.Foreground = fgBrush;
        PortalIconButton.Foreground = fgBrush;
        RefreshIconButton.Foreground = fgBrush;
        SettingsIconButton.Foreground = fgBrush;
    }

    private static SolidColorBrush GetContrastingTextBrush(System.Windows.Media.Color bg)
    {
        double luminance = (0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B) / 255.0;
        return luminance > 0.58
            ? new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#09090B"))
            : System.Windows.Media.Brushes.White;
    }

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        _longPressTimer.Stop();

        if (!_isPointerDown || _hasMovedDuringDrag || !_isPressOnStatusIcon || _isActionBusy)
            return;

        if (!_snapService.IsCursorInsideWindow())
            return;

        _isLongPressArmed = true;
        _isCursorInsideDuringLongPress = true;
        ApplySettingsAndVisuals();
    }

    private void OnOverlayMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        RecordInteraction();
        _hoverCollapseTimer.Stop();

        var dep = e.OriginalSource as DependencyObject;
        if (dep != null && IsInsideButton(dep))
            return;

        bool pressedStatusIcon = dep == null || !IsInsideElement(dep, ActionPanel);

        // 더블클릭 시 휴게 <-> 근무중 Y/N 확인 팝업 후 전환
        if (e.ClickCount == 2 && pressedStatusIcon && !_isActionBusy)
        {
            _longPressTimer.Stop();
            _isPointerDown = false;
            _hasMovedDuringDrag = false;
            _isLongPressArmed = false;
            _isCursorInsideDuringLongPress = false;
            _snapService.IsDraggingOverlay = false;
            ((UIElement)sender).ReleaseMouseCapture();

            var curStatus = _attendanceService.CurrentSnapshot.Status;
            if (curStatus == WorkStatusKind.NeedsLogin)
            {
                OpenPortalWindow();
                e.Handled = true;
                return;
            }
            if (curStatus == WorkStatusKind.Unknown && !_attendanceService.IsExtensionConnected)
            {
                OpenExtensionInstallFolder(this);
                e.Handled = true;
                return;
            }
            if (curStatus == WorkStatusKind.Working)
            {
                var confirmPopup = new ConfirmClockOutWindow(this, "휴게 할래요?", "#F59E0B");
                bool confirmed = confirmPopup.ShowDialog() == true && confirmPopup.IsConfirmed;
                if (!IsMouseOver && !_isPointerDown)
                {
                    SetExpandedMode(false);
                }
                if (confirmed)
                {
                    _ = ExecuteBreakActionAsync(true);
                }
            }
            else if (curStatus == WorkStatusKind.Break)
            {
                var confirmPopup = new ConfirmClockOutWindow(this, "업무 복귀할래요?", "#10B981");
                bool confirmed = confirmPopup.ShowDialog() == true && confirmPopup.IsConfirmed;
                if (!IsMouseOver && !_isPointerDown)
                {
                    SetExpandedMode(false);
                }
                if (confirmed)
                {
                    _ = ExecuteBreakActionAsync(false);
                }
            }
            else if (curStatus == WorkStatusKind.OffWork)
            {
                var snapshot = _attendanceService.CurrentSnapshot;
                string message = snapshot.IsResumeWorkAvailable
                    ? "추가 업무 진행하는 건가요?"
                    : "출근 할래요?";
                var confirmPopup = new ConfirmClockOutWindow(this, message, "#10B981");
                bool confirmed = confirmPopup.ShowDialog() == true && confirmPopup.IsConfirmed;
                if (!IsMouseOver && !_isPointerDown)
                {
                    SetExpandedMode(false);
                }
                if (confirmed)
                {
                    if (snapshot.IsResumeWorkAvailable)
                    {
                        _ = ExecuteResumeWorkActionAsync();
                    }
                    else
                    {
                        _ = ExecuteClockActionAsync(targetClockIn: true);
                    }
                }
            }

            e.Handled = true;
            return;
        }

        _isPointerDown = true;
        _hasMovedDuringDrag = false;
        _isLongPressArmed = false;
        _isCursorInsideDuringLongPress = true;
        _isPressOnStatusIcon = pressedStatusIcon;

        _longPressTimer.Stop();
        if (_isPressOnStatusIcon && !_isActionBusy)
        {
            _longPressTimer.Start();
        }

        _snapService.BeginDrag();
        ((UIElement)sender).CaptureMouse();
    }

    private void OnOverlayMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        RecordInteraction();

        if (!_isPointerDown)
            return;

        // 롱프레스(꾹 누르기)가 활성화된 상태에서는 창을 드래그하지 않고,
        // 커서가 위젯 내부에 있는지 여부만 실시간 추적 (위젯 밖으로 나가면 무시)
        if (_isLongPressArmed)
        {
            bool inside = _snapService.IsCursorInsideWindow();
            if (inside != _isCursorInsideDuringLongPress)
            {
                _isCursorInsideDuringLongPress = inside;
                ApplySettingsAndVisuals();
            }
            return;
        }

        if (!_hasMovedDuringDrag && _snapService.HasExceededDragThreshold())
        {
            _longPressTimer.Stop();
            _hasMovedDuringDrag = true;

            // 드래그 시작 시 즉시 호버 액션바를 축소하여 경계 스냅 기준 크기를 고정
            ActionPanel.Visibility = Visibility.Collapsed;
            if (!_settingsService.Current.WidgetExpandedMode)
            {
                SubStatusText.Visibility = Visibility.Collapsed;
            }
            UpdateLayout();
            _snapService.AdjustDragOriginAfterMiniCollapse();
        }

        if (_hasMovedDuringDrag)
        {
            _snapService.UpdateDragPositionFromCursor();
        }
    }

    private async void OnOverlayMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        RecordInteraction();
        _longPressTimer.Stop();

        if (!_isPointerDown)
            return;

        bool wasDragging = _hasMovedDuringDrag;
        bool wasLongPressArmed = _isLongPressArmed;
        bool releasedInsideWidget = _snapService.IsCursorInsideWindow();

        _isPointerDown = false;
        _hasMovedDuringDrag = false;
        _isPressOnStatusIcon = false;
        _isLongPressArmed = false;
        _isCursorInsideDuringLongPress = false;
        _snapService.IsDraggingOverlay = false;
        ((UIElement)sender).ReleaseMouseCapture();

        ApplySettingsAndVisuals();

        if (wasDragging)
        {
            UpdateLayout();
            _snapService.EvaluateMagneticSnap(applyPosition: true);
            SaveCurrentWidgetPosition();
            return;
        }

        if (wasLongPressArmed)
        {
            // 마우스가 위젯 바깥으로 나간 상태에서 press up 한 경우 무시
            if (!releasedInsideWidget)
            {
                if (!IsMouseOver)
                {
                    SetExpandedMode(false);
                }
                return;
            }

            await HandleStatusIconLongPressReleaseAsync();
            return;
        }

        if (IsMouseOver)
        {
            SetExpandedMode(true);
        }
    }

    private void OnOverlayMouseWheel(object sender, MouseWheelEventArgs e)
    {
        RecordInteraction();

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            double step = e.Delta > 0 ? 0.05 : -0.05;
            double nextScale = Math.Clamp(_settingsService.Current.WidgetScale + step, 0.70, 3.00);
            _settingsService.SaveAndApply(s => s.WidgetScale = nextScale);
            e.Handled = true;
        }
    }

    private void OnOverlayMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        RecordInteraction();
        _hoverCollapseTimer.Stop();

        if (!_isPointerDown)
        {
            SetExpandedMode(true);
        }
    }

    private void OnOverlayMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        RecordInteraction();

        if (!_isPointerDown)
        {
            _hoverCollapseTimer.Stop();
            _hoverCollapseTimer.Start();
        }
    }

    private void SetExpandedMode(bool expanded)
    {
        Visibility target = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (ActionPanel.Visibility != target)
        {
            ActionPanel.Visibility = target;
            if (IsLoaded && !_isPointerDown)
            {
                UpdateLayout();
                _snapService.AlignToSnappedEdges();
            }
        }
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source != null)
        {
            if (source is System.Windows.Controls.Button)
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private static bool IsInsideElement(DependencyObject? source, DependencyObject target)
    {
        while (source != null)
        {
            if (ReferenceEquals(source, target))
                return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private async Task HandleStatusIconLongPressReleaseAsync()
    {
        if (_isActionBusy)
            return;

        var snapshot = _attendanceService.CurrentSnapshot;
        if (snapshot.Status == WorkStatusKind.NeedsLogin)
        {
            OpenPortalWindow();
            return;
        }
        if (snapshot.Status == WorkStatusKind.Unknown && !_attendanceService.IsExtensionConnected)
        {
            OpenExtensionInstallFolder(this);
            return;
        }

        // 근무중 또는 휴게 상태일 때 꾹 누르고 위젯 안에서 떼면 "퇴근 할래요?" Y/N 팝업 표시
        if (snapshot.Status == WorkStatusKind.Working || snapshot.Status == WorkStatusKind.Break)
        {
            var confirmPopup = new ConfirmClockOutWindow(this);
            bool confirmed = confirmPopup.ShowDialog() == true && confirmPopup.IsConfirmed;
            if (!IsMouseOver && !_isPointerDown)
            {
                SetExpandedMode(false);
            }
            if (!confirmed)
                return;

            await ExecuteClockActionAsync(targetClockIn: false);
            return;
        }

        // 퇴근 상태에서 업무 복귀가 가능한 경우(퇴근 -> 업무) "추가 업무 진행하는 건가요?" 팝업으로 실수 방지
        if (snapshot.IsResumeWorkAvailable)
        {
            var confirmPopup = new ConfirmClockOutWindow(this, "추가 업무 진행하는 건가요?", "#10B981");
            bool confirmed = confirmPopup.ShowDialog() == true && confirmPopup.IsConfirmed;
            if (!IsMouseOver && !_isPointerDown)
            {
                SetExpandedMode(false);
            }
            if (!confirmed)
                return;

            await ExecuteResumeWorkActionAsync();
            return;
        }

        // 퇴근 상태에서 첫 출근 시 꾹 누르고 위젯 안에서 떼면 팝업 없이 출근으로 바로 변경
        await ExecuteClockActionAsync(targetClockIn: true);
    }

    private async void OnMenuClockActionClick(object sender, RoutedEventArgs e)
    {
        RecordInteraction();
        var snapshot = _attendanceService.CurrentSnapshot;
        if (snapshot.Status == WorkStatusKind.NeedsLogin)
        {
            OpenPortalWindow();
            return;
        }
        if (snapshot.Status == WorkStatusKind.Unknown && !_attendanceService.IsExtensionConnected)
        {
            OpenExtensionInstallFolder(this);
            return;
        }

        if (snapshot.Status == WorkStatusKind.Working)
        {
            var confirmPopup = new ConfirmClockOutWindow(this);
            bool confirmed = confirmPopup.ShowDialog() == true && confirmPopup.IsConfirmed;
            if (!confirmed)
                return;

            await ExecuteClockActionAsync(targetClockIn: false);
        }
        else if (snapshot.IsResumeWorkAvailable)
        {
            var confirmPopup = new ConfirmClockOutWindow(this, "추가 업무 진행하는 건가요?", "#10B981");
            bool confirmed = confirmPopup.ShowDialog() == true && confirmPopup.IsConfirmed;
            if (!confirmed)
                return;

            await ExecuteResumeWorkActionAsync();
        }
        else
        {
            await ExecuteClockActionAsync(targetClockIn: true);
        }
    }

    private async Task ExecuteResumeWorkActionAsync()
    {
        if (_isActionBusy)
            return;

        _isActionBusy = true;
        ApplySettingsAndVisuals();

        try
        {
            _attendanceService.SetManualStatusOverride(WorkStatusKind.Working);
            var (success, _) = await _attendanceService.TriggerResumeWorkActionAsync();
            if (!success && _attendanceService.CurrentSnapshot.Status == WorkStatusKind.NeedsLogin)
            {
                OpenPortalWindow();
            }
        }
        finally
        {
            _isActionBusy = false;
            ApplySettingsAndVisuals();
        }
    }

    private async Task ExecuteClockActionAsync(bool targetClockIn)
    {
        if (_isActionBusy)
            return;

        _isActionBusy = true;
        ApplySettingsAndVisuals();

        try
        {
            // 위젯 상태를 즉시 목표 상태(출근/퇴근)로 반영하고 크롬 확장프로그램을 통해 다우오피스 액션 트리거
            _attendanceService.SetManualStatusOverride(targetClockIn ? WorkStatusKind.Working : WorkStatusKind.OffWork);
            var (success, _) = await _attendanceService.TriggerClockActionAsync(targetClockIn);
            if (!success && _attendanceService.CurrentSnapshot.Status == WorkStatusKind.NeedsLogin)
            {
                OpenPortalWindow();
            }
        }
        finally
        {
            _isActionBusy = false;
            ApplySettingsAndVisuals();
        }
    }

    private async Task ExecuteBreakActionAsync(bool targetBreak)
    {
        if (_isActionBusy)
            return;

        _isActionBusy = true;
        ApplySettingsAndVisuals();

        try
        {
            _attendanceService.SetManualStatusOverride(targetBreak ? WorkStatusKind.Break : WorkStatusKind.Working);
            var (success, _) = await _attendanceService.TriggerBreakActionAsync(targetBreak);
            if (!success && _attendanceService.CurrentSnapshot.Status == WorkStatusKind.NeedsLogin)
            {
                OpenPortalWindow();
            }
        }
        finally
        {
            _isActionBusy = false;
            ApplySettingsAndVisuals();
        }
    }

    private void OnContextMenuOpened(object sender, RoutedEventArgs e)
    {
        RecordInteraction();
        _hoverCollapseTimer.Stop();
        OverlayContextMenu.Placement = PlacementMode.MousePoint;
        MenuExpandedMode.IsChecked = _settingsService.Current.WidgetExpandedMode;
        MenuShowCategoryLabels.IsChecked = _settingsService.Current.ShowCategoryLabels;
        MenuShowCategoryLabels.Visibility = _settingsService.Current.WidgetExpandedMode ? Visibility.Visible : Visibility.Collapsed;
        MenuAlwaysOnTop.IsChecked = _settingsService.Current.AlwaysOnTop;
        MenuRunAtStartup.IsChecked = _settingsService.Current.RunAtStartup;

        var snapshot = _attendanceService.CurrentSnapshot;
        if (snapshot.Status == WorkStatusKind.NeedsLogin)
        {
            MenuClockActionItem.Header = "다우오피스 로그인...";
        }
        else if (snapshot.Status == WorkStatusKind.Unknown && !_attendanceService.IsExtensionConnected)
        {
            MenuClockActionItem.Header = "크롬 확장프로그램 연결 필요...";
        }
        else if (snapshot.Status == WorkStatusKind.Working)
        {
            MenuClockActionItem.Header = "퇴근하기";
        }
        else
        {
            MenuClockActionItem.Header = snapshot.IsResumeWorkAvailable ? "업무 복귀" : "출근하기";
        }
    }

    private void OnOpenDashboardClick(object sender, RoutedEventArgs e)
    {
        RecordInteraction();

        if (_dashboardWindow != null && _dashboardWindow.IsLoaded)
        {
            if (_dashboardWindow.WindowState == WindowState.Minimized)
            {
                _dashboardWindow.WindowState = WindowState.Normal;
            }
            _dashboardWindow.Activate();
            return;
        }

        _dashboardWindow = new DashboardWindow(_settingsService, _attendanceService, _analyticsService);
        _dashboardWindow.Closed += (_, _) => _dashboardWindow = null;
        _dashboardWindow.Show();
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        RecordInteraction();

        if (_settingsWindow != null && _settingsWindow.IsLoaded)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settingsService, _autoUpdateService, _attendanceService);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void OnMenuExpandedModeClick(object sender, RoutedEventArgs e)
    {
        bool next = MenuExpandedMode.IsChecked;
        _settingsService.SaveAndApply(s => s.WidgetExpandedMode = next);
    }

    private void OnMenuShowCategoryLabelsClick(object sender, RoutedEventArgs e)
    {
        bool next = MenuShowCategoryLabels.IsChecked;
        _settingsService.SaveAndApply(s => s.ShowCategoryLabels = next);
    }

    private void OnMenuAlwaysOnTopClick(object sender, RoutedEventArgs e)
    {
        bool next = MenuAlwaysOnTop.IsChecked;
        _settingsService.SaveAndApply(s => s.AlwaysOnTop = next);
    }

    private void OnMenuRunAtStartupClick(object sender, RoutedEventArgs e)
    {
        bool next = MenuRunAtStartup.IsChecked;
        _settingsService.SaveAndApply(s => s.RunAtStartup = next);
    }

    private void OnMenuQuickScaleClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.MenuItem item && item.Tag is string tagStr &&
            double.TryParse(tagStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double scale))
        {
            _settingsService.SaveAndApply(s => s.WidgetScale = scale);
        }
    }

    private void OnOpenPortalClick(object sender, RoutedEventArgs e)
    {
        RecordInteraction();
        OpenPortalWindow();
    }

    private void OpenPortalWindow()
    {
        _attendanceService.OpenPortalInBrowser();
    }

    private void TogglePortalWindowFromHotKey()
    {
        Dispatcher.Invoke(() =>
        {
            OpenPortalWindow();
        });
    }

    private void OnOpenExtensionFolderClick(object sender, RoutedEventArgs e)
    {
        RecordInteraction();
        OpenExtensionInstallFolder(this);
    }

    public static void OpenExtensionInstallFolder(Window? owner)
    {
        ChromeExtensionBridgeService.SyncExtensionFilesToLocalAppData();
        string extPath = ChromeExtensionBridgeService.InstalledExtensionFolderPath;

        try
        {
            System.Windows.Clipboard.SetText(extPath);
        }
        catch
        {
            // Ignore clipboard lock errors
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{extPath}\"")
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore explorer launch errors
        }

        string guide =
            $"크롬 확장프로그램 폴더 경로가 클립보드에 복사되었습니다.\n\n" +
            $"경로: {extPath}\n\n" +
            $"[설치 방법]\n" +
            $"1. Chrome 주소창에 chrome://extensions 입력 후 이동\n" +
            $"2. 우측 상단 '개발자 모드' 켜기\n" +
            $"3. '압축해제된 확장 프로그램을 로드합니다' 클릭 후 위 폴더 선택";

        if (owner != null && owner.IsLoaded)
        {
            System.Windows.MessageBox.Show(owner, guide, "WorkDot 크롬 확장프로그램 설치", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            System.Windows.MessageBox.Show(guide, "WorkDot 크롬 확장프로그램 설치", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RecordInteraction();
        _attendanceService.ClearManualStatusOverride();
        await _attendanceService.RefreshStatusAsync(isUserAction: true);
        _ = _analyticsService.SyncMonthAsync(DateTime.Today.Year, DateTime.Today.Month, isUserAction: false);
        if (_attendanceService.CurrentSnapshot.Status == WorkStatusKind.NeedsLogin)
        {
            OpenPortalWindow();
        }
    }

    private void OnForceWorkingClick(object sender, RoutedEventArgs e)
    {
        _ = ExecuteBreakActionAsync(false);
    }

    private void OnForceBreakClick(object sender, RoutedEventArgs e)
    {
        _ = ExecuteBreakActionAsync(true);
    }

    private void OnForceOffWorkClick(object sender, RoutedEventArgs e)
    {
        _attendanceService.SetManualStatusOverride(WorkStatusKind.OffWork);
    }

    private void OnSnapToTaskbarClick(object sender, RoutedEventArgs e)
    {
        ActionPanel.Visibility = Visibility.Collapsed;
        UpdateLayout();
        _snapService.SnapToTaskbarDefault();
        SaveCurrentWidgetPosition();
    }

    private void RestoreWidgetPositionOrSnapDefault()
    {
        var s = _settingsService.Current;
        if (s.WidgetLeft.HasValue && s.WidgetTop.HasValue &&
            !double.IsNaN(s.WidgetLeft.Value) && !double.IsNaN(s.WidgetTop.Value))
        {
            double savedLeft = s.WidgetLeft.Value;
            double savedTop = s.WidgetTop.Value;

            if (IsPositionOnScreen(savedLeft, savedTop, Width, Height))
            {
                Left = savedLeft;
                Top = savedTop;
                UpdateLayout();
                _snapService.EvaluateMagneticSnap(applyPosition: true);
                return;
            }
        }

        _snapService.SnapToTaskbarDefault();
    }

    private static bool IsPositionOnScreen(double left, double top, double width, double height)
    {
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vWidth = SystemParameters.VirtualScreenWidth;
        double vHeight = SystemParameters.VirtualScreenHeight;

        Rect virtualScreen = new(vLeft, vTop, vWidth, vHeight);
        Rect widgetRect = new(left, top, Math.Max(width, 40), Math.Max(height, 40));

        virtualScreen.Intersect(widgetRect);
        return !virtualScreen.IsEmpty && virtualScreen.Width >= 30 && virtualScreen.Height >= 30;
    }

    private void SaveCurrentWidgetPosition()
    {
        if (WindowState != WindowState.Normal || double.IsNaN(Left) || double.IsNaN(Top))
            return;

        if (Left < -10000 || Top < -10000)
            return;

        _settingsService.SaveAndApply(s =>
        {
            s.WidgetLeft = Math.Round(Left, 1);
            s.WidgetTop = Math.Round(Top, 1);
        });
    }

    private void OnHideOverlayClick(object sender, RoutedEventArgs e)
    {
        ToggleOverlayVisibility();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        System.Windows.Application.Current.Shutdown();
    }
}

using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using WorkDot.Services;

namespace WorkDot;

public partial class SettingsWindow : Window
{
    private readonly AppSettingsService _settingsService;
    private readonly AutoUpdateService _autoUpdateService;
    private readonly DaouAttendanceService? _attendanceService;
    private readonly DispatcherTimer _feedbackResetTimer;
    private bool _isLoadingUi = true;
    private bool _isManualChecking;

    public SettingsWindow(
        AppSettingsService settingsService,
        AutoUpdateService autoUpdateService,
        DaouAttendanceService? attendanceService = null)
    {
        _settingsService = settingsService;
        _autoUpdateService = autoUpdateService;
        _attendanceService = attendanceService;
        _isLoadingUi = true;

        InitializeComponent();

        _feedbackResetTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3.5)
        };
        _feedbackResetTimer.Tick += (_, _) =>
        {
            _feedbackResetTimer.Stop();
            ResetCheckUpdateButtonVisual();
        };

        string version = AppSettingsService.AppVersion;
        VersionBadgeText.Text = version;
        CheckUpdateButton.ToolTip = _autoUpdateService.LastStatusMessage;

        _autoUpdateService.StatusChanged += OnAutoUpdateStatusChanged;
        if (_attendanceService != null)
        {
            _attendanceService.BridgeConnectionChanged += OnBridgeConnectionChanged;
        }
        Closed += (_, _) =>
        {
            _feedbackResetTimer.Stop();
            _autoUpdateService.StatusChanged -= OnAutoUpdateStatusChanged;
            if (_attendanceService != null)
            {
                _attendanceService.BridgeConnectionChanged -= OnBridgeConnectionChanged;
            }
        };

        UpdateExtensionConnectionVisual();
        PopulateFontFamilies();
        LoadSettingsIntoUi();
    }

    private void PopulateFontFamilies()
    {
        var fontItems = new List<string>();

        string[] presets =
        [
            "Cascadia Mono, Consolas",
            "Cascadia Mono",
            "Cascadia Code",
            "Consolas",
            "JetBrains Mono",
            "D2Coding",
            "Pretendard",
            "Segoe UI",
            "Segoe UI Variable Display",
            "Malgun Gothic"
        ];

        foreach (var p in presets)
        {
            fontItems.Add(p);
        }

        try
        {
            foreach (var family in Fonts.SystemFontFamilies.OrderBy(f => f.Source))
            {
                string name = family.Source;
                if (!name.StartsWith("@") && !fontItems.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    fontItems.Add(name);
                }
            }
        }
        catch
        {
            // Ignore system font enumeration errors
        }

        TimeFontComboBox.ItemsSource = fontItems;
    }

    private void OnAutoUpdateStatusChanged(string status)
    {
        Dispatcher.Invoke(() =>
        {
            if (CheckUpdateButton != null)
            {
                CheckUpdateButton.ToolTip = status;
                if (_isManualChecking)
                {
                    CheckUpdateButton.Content = status;
                }
            }
        });
    }

    private void ResetCheckUpdateButtonVisual()
    {
        if (CheckUpdateButton == null)
            return;

        CheckUpdateButton.Content = "업데이트 확인";
        CheckUpdateButton.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E4E4E7"));
        CheckUpdateButton.BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#27272A"));
    }

    private void ShowCheckUpdateFeedback(string text, string colorHex)
    {
        if (CheckUpdateButton == null)
            return;

        var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(colorHex);
        CheckUpdateButton.Content = text;
        CheckUpdateButton.Foreground = new SolidColorBrush(c);
        CheckUpdateButton.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(140, c.R, c.G, c.B));
        _feedbackResetTimer.Stop();
        _feedbackResetTimer.Start();
    }

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void LoadSettingsIntoUi()
    {
        _isLoadingUi = true;
        try
        {
            var s = _settingsService.Current;

            ThemeSystemRadio.IsChecked = s.ThemeMode == WidgetThemeMode.System;
            ThemeDarkRadio.IsChecked = s.ThemeMode == WidgetThemeMode.Dark;
            ThemeLightRadio.IsChecked = s.ThemeMode == WidgetThemeMode.Light;

            OpacitySlider.Value = s.WidgetOpacity;
            OpacityValueText.Text = $"{(int)Math.Round(s.WidgetOpacity * 100)}%";

            ScaleSlider.Value = s.WidgetScale;
            ScaleValueText.Text = $"{(int)Math.Round(s.WidgetScale * 100)}%";

            string currentFont = s.TimeFontFamily;
            if (TimeFontComboBox.ItemsSource is IEnumerable<string> items)
            {
                string? matched = items.FirstOrDefault(f => string.Equals(f, currentFont, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    TimeFontComboBox.SelectedItem = matched;
                }
                else
                {
                    TimeFontComboBox.SelectedIndex = 0;
                }
            }
            try
            {
                FontPreviewText.FontFamily = new System.Windows.Media.FontFamily(s.TimeFontFamily);
            }
            catch
            {
                // Fallback
            }

            ExpandedModeCheck.IsChecked = s.WidgetExpandedMode;
            ShowClockInCheck.IsChecked = s.ShowClockInColumn;
            ShowWorkCheck.IsChecked = s.ShowWorkColumn;
            ShowBreakCheck.IsChecked = s.ShowBreakColumn;
            ShowClockOutCheck.IsChecked = s.ShowClockOutColumn;
            ShowMonthlyCheck.IsChecked = s.ShowMonthlyColumn;
            ShowDailyAvgCheck.IsChecked = s.ShowDailyAvgColumn;
            ShowCategoryLabelsCheck.IsChecked = s.ShowCategoryLabels;
            UpdateCategoryFontSizeControlState(s.ShowCategoryLabels);

            CategoryFontSizeSlider.Value = s.CategoryFontSize;
            CategoryFontSizeValueText.Text = $"{s.CategoryFontSize:0.#}pt";

            TimeFontSizeSlider.Value = s.TimeFontSize;
            TimeFontSizeValueText.Text = $"{s.TimeFontSize:0.#}pt";

            AlwaysOnTopCheck.IsChecked = s.AlwaysOnTop;
            RunAtStartupCheck.IsChecked = s.RunAtStartup;
            AutoUpdateCheck.IsChecked = s.AutoUpdateEnabled;

            UpdateHotKeyVisual(s.PortalHotKey);
        }
        finally
        {
            _isLoadingUi = false;
        }
    }

    private void OnThemeRadioChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || _settingsService == null)
            return;

        WidgetThemeMode mode = WidgetThemeMode.System;
        if (ThemeDarkRadio.IsChecked == true)
            mode = WidgetThemeMode.Dark;
        else if (ThemeLightRadio.IsChecked == true)
            mode = WidgetThemeMode.Light;

        _settingsService.SaveAndApply(s => s.ThemeMode = mode);
    }

    private void OnOpacitySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi || _settingsService == null || OpacityValueText == null)
            return;

        double val = Math.Round(e.NewValue, 2);
        OpacityValueText.Text = $"{(int)Math.Round(val * 100)}%";
        _settingsService.SaveAndApply(s => s.WidgetOpacity = val);
    }

    private void OnScaleSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi || _settingsService == null || ScaleValueText == null)
            return;

        double val = Math.Round(e.NewValue, 2);
        ScaleValueText.Text = $"{(int)Math.Round(val * 100)}%";
        _settingsService.SaveAndApply(s => s.WidgetScale = val);
    }

    private void OnQuickScaleClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tagStr &&
            double.TryParse(tagStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double scale))
        {
            ScaleSlider.Value = scale;
        }
    }

    private void OnTimeFontComboBoxSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingUi || _settingsService == null || TimeFontComboBox == null)
            return;

        if (TimeFontComboBox.SelectedItem is string fontName && !string.IsNullOrWhiteSpace(fontName))
        {
            try
            {
                FontPreviewText.FontFamily = new System.Windows.Media.FontFamily(fontName);
            }
            catch
            {
                // Fallback
            }
            _settingsService.SaveAndApply(s => s.TimeFontFamily = fontName);
        }
    }

    private void UpdateHotKeyVisual(string? hotKey)
    {
        bool isNone = string.IsNullOrWhiteSpace(hotKey) || string.Equals(hotKey, "None", StringComparison.OrdinalIgnoreCase);
        if (HotKeyInputBox != null)
        {
            HotKeyInputBox.Text = isNone ? "사용 안 함" : hotKey!;
        }
        if (HotKeyStatusText != null)
        {
            if (isNone)
            {
                HotKeyStatusText.Text = "단축키 해제됨";
                HotKeyStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#71717A"));
            }
            else
            {
                HotKeyStatusText.Text = "전역 단축키 활성화됨";
                HotKeyStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981"));
            }
        }
    }

    private void SetHotKey(string gesture)
    {
        bool isNone = string.IsNullOrWhiteSpace(gesture) || string.Equals(gesture, "None", StringComparison.OrdinalIgnoreCase);
        string normalized = isNone ? "None" : gesture;

        UpdateHotKeyVisual(normalized);
        _settingsService.SaveAndApply(s => s.PortalHotKey = normalized);
    }

    private void OnHotKeyInputBoxPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        e.Handled = true;

        Key key = (e.Key == Key.System ? e.SystemKey : e.Key);

        if (key is Key.Back or Key.Delete or Key.Escape)
        {
            SetHotKey("None");
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin)
        {
            return;
        }

        ModifierKeys modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.None && !(key >= Key.F1 && key <= Key.F24))
        {
            return;
        }

        string gesture = GlobalHotKeyService.NormalizeGestureString(modifiers, key);
        if (!string.IsNullOrWhiteSpace(gesture))
        {
            SetHotKey(gesture);
        }
    }

    private void OnClearHotKeyClick(object sender, RoutedEventArgs e)
    {
        SetHotKey("None");
    }

    private void OnPresetHotKeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tagStr && !string.IsNullOrWhiteSpace(tagStr))
        {
            SetHotKey(tagStr);
        }
    }

    private void OnCategoryFontSizeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi || _settingsService == null || CategoryFontSizeValueText == null)
            return;

        double val = Math.Round(e.NewValue * 2.0, MidpointRounding.AwayFromZero) / 2.0;
        CategoryFontSizeValueText.Text = $"{val:0.#}pt";
        _settingsService.SaveAndApply(s => s.CategoryFontSize = val);
    }

    private void OnTimeFontSizeSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingUi || _settingsService == null || TimeFontSizeValueText == null)
            return;

        double val = Math.Round(e.NewValue * 2.0, MidpointRounding.AwayFromZero) / 2.0;
        TimeFontSizeValueText.Text = $"{val:0.#}pt";
        _settingsService.SaveAndApply(s => s.TimeFontSize = val);
    }

    private void UpdateCategoryFontSizeControlState(bool enabled)
    {
        if (CategoryFontSizeHeaderPanel != null)
            CategoryFontSizeHeaderPanel.Opacity = enabled ? 1.0 : 0.45;
        if (CategoryFontSizeSlider != null)
            CategoryFontSizeSlider.IsEnabled = enabled;
    }

    private void OnBehaviorCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi || _settingsService == null)
            return;

        bool expandedMode = ExpandedModeCheck.IsChecked == true;
        bool showClockIn = ShowClockInCheck.IsChecked == true;
        bool showWork = ShowWorkCheck.IsChecked == true;
        bool showBreak = ShowBreakCheck.IsChecked == true;
        bool showClockOut = ShowClockOutCheck.IsChecked == true;
        bool showMonthly = ShowMonthlyCheck.IsChecked == true;
        bool showDailyAvg = ShowDailyAvgCheck.IsChecked == true;
        bool showCategoryLabels = ShowCategoryLabelsCheck.IsChecked == true;
        bool topMost = AlwaysOnTopCheck.IsChecked == true;
        bool startup = RunAtStartupCheck.IsChecked == true;
        bool autoUpdate = AutoUpdateCheck.IsChecked == true;

        UpdateCategoryFontSizeControlState(showCategoryLabels);

        _settingsService.SaveAndApply(s =>
        {
            s.WidgetExpandedMode = expandedMode;
            s.ShowClockInColumn = showClockIn;
            s.ShowWorkColumn = showWork;
            s.ShowBreakColumn = showBreak;
            s.ShowClockOutColumn = showClockOut;
            s.ShowMonthlyColumn = showMonthly;
            s.ShowDailyAvgColumn = showDailyAvg;
            s.ShowCategoryLabels = showCategoryLabels;
            s.AlwaysOnTop = topMost;
            s.RunAtStartup = startup;
            s.AutoUpdateEnabled = autoUpdate;
        });
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        if (CheckUpdateButton == null || _isManualChecking)
            return;

        _feedbackResetTimer.Stop();
        _isManualChecking = true;
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "릴리즈 확인 중...";
        CheckUpdateButton.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#A1A1AA"));

        try
        {
            var result = await _autoUpdateService.CheckForUpdateAsync();
            if (result.IsUpdateAvailable)
            {
                if (!string.IsNullOrWhiteSpace(result.DownloadUrl) && !string.IsNullOrWhiteSpace(result.AssetName))
                {
                    ShowCheckUpdateFeedback($"업데이트 중 ({result.LatestVersionTag})...", "#10B981");
                    bool ok = await _autoUpdateService.DownloadAndApplyUpdateAsync(result.DownloadUrl, result.AssetName);
                    if (!ok)
                    {
                        ShowCheckUpdateFeedback("업데이트 적용 실패", "#EF4444");
                    }
                }
                else
                {
                    ShowCheckUpdateFeedback($"새 버전 {result.LatestVersionTag} (페이지 이동)", "#10B981");
                    try
                    {
                        Process.Start(new ProcessStartInfo(AutoUpdateService.GitHubReleasesUrl)
                        {
                            UseShellExecute = true
                        });
                    }
                    catch
                    {
                        // Ignore
                    }
                }
            }
            else if (result.Message.Contains("릴리스 없음", StringComparison.Ordinal))
            {
                ShowCheckUpdateFeedback("배포된 릴리즈 없음", "#F59E0B");
            }
            else if (result.Message.Contains("실패", StringComparison.Ordinal))
            {
                ShowCheckUpdateFeedback("업데이트 확인 실패", "#EF4444");
            }
            else
            {
                ShowCheckUpdateFeedback($"최신 버전입니다 ({result.CurrentVersionTag})", "#10B981");
            }
        }
        finally
        {
            _isManualChecking = false;
            CheckUpdateButton.IsEnabled = true;
        }
    }

    private void OnBridgeConnectionChanged(bool _)
    {
        Dispatcher.Invoke(UpdateExtensionConnectionVisual);
    }

    private void UpdateExtensionConnectionVisual()
    {
        if (ExtensionStatusText == null || _attendanceService == null)
            return;

        if (_attendanceService.IsExtensionConnected)
        {
            ExtensionStatusText.Text = $"연결됨 (포트 {_attendanceService.BridgePort})";
            ExtensionStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981"));
        }
        else
        {
            ExtensionStatusText.Text = "연결 대기 중";
            ExtensionStatusText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F59E0B"));
        }
    }

    private void OnOpenExtensionFolderClick(object sender, RoutedEventArgs e)
    {
        MainWindow.OpenExtensionInstallFolder(this);
    }

    private void OnOpenGitHubRepoClick(object sender, RoutedEventArgs e)
    {
        AutoUpdateService.OpenGitHubRepository();
    }

    private void OnResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        _settingsService.ResetToDefaults();
        LoadSettingsIntoUi();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}

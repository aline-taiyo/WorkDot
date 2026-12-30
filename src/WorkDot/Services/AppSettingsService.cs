using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using Microsoft.Win32;

namespace WorkDot.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WidgetThemeMode
{
    System, // 윈도우 테마에 따라 자동 조정
    Dark,   // 다크 고정
    Light   // 라이트 고정
}

public sealed class AppSettings
{
    public WidgetThemeMode ThemeMode { get; set; } = WidgetThemeMode.System;
    public string WorkingColorHex { get; set; } = "#10B981"; // 기본 네온 에메랄드 그린
    public string OffWorkColorHex { get; set; } = "#EF4444"; // 기본 루비 레드
    public double WidgetOpacity { get; set; } = 1.0;         // 0.25 ~ 1.0 (기본 100%)
    public double WidgetScale { get; set; } = 2.0;           // 0.70 ~ 3.00 (기본 200%)
    public string TimeFontFamily { get; set; } = "Cascadia Mono, Consolas"; // 위젯 시간 표시 폰트
    public string PortalHotKey { get; set; } = "Ctrl+Shift+F5"; // 근태홈 열기 기본 단축키
    public double? WidgetLeft { get; set; }                  // 이전 위젯 X 위치 (DIP)
    public double? WidgetTop { get; set; }                   // 이전 위젯 Y 위치 (DIP)
    public double? DashboardLeft { get; set; }               // 대시보드 창 X 위치 (DIP)
    public double? DashboardTop { get; set; }                // 대시보드 창 Y 위치 (DIP)
    public double? DashboardWidth { get; set; }              // 대시보드 창 너비 (DIP)
    public double? DashboardHeight { get; set; }             // 대시보드 창 높이 (DIP)
    public bool DashboardMaximized { get; set; }             // 대시보드 창 최대화 상태 여부
    public bool WidgetExpandedMode { get; set; } = true;     // 위젯 확장 모드 (기본 활성화)
    public bool ShowCategoryLabels { get; set; } = true;     // 확장 모드: 출근·근무·휴게·퇴근 라벨 글자 표시 여부
    public double CategoryFontSize { get; set; } = 7.0;      // 확장 모드 카테고리 라벨 글자 크기 (7.0 ~ 18.0, 기본 7pt)
    public double TimeFontSize { get; set; } = 11.5;         // 확장 모드/시간 숫자 글자 크기 (8.0 ~ 22.0, 기본 11.5pt)
    public bool ShowClockInColumn { get; set; } = true;      // 확장 모드: 출근 표시 여부
    public bool ShowWorkColumn { get; set; } = true;         // 확장 모드: 근무 표시 여부
    public bool ShowBreakColumn { get; set; } = true;        // 확장 모드: 휴게 표시 여부
    public bool ShowClockOutColumn { get; set; } = true;     // 확장 모드: 퇴근 표시 여부
    public bool ShowMonthlyColumn { get; set; } = false;     // 확장 모드: 이번 달 누적 근무시간 표시 여부
    public bool ShowDailyAvgColumn { get; set; } = false;    // 확장 모드: 앞으로 하루 평균 필요 근무시간 표시 여부
    public double StandardDailyWorkHours { get; set; } = 8.0; // 일일 기준 근무시간 (기본 8.0시간)
    public bool AlwaysOnTop { get; set; } = true;
    public bool ShowInTaskbar { get; set; } = false;         // 작업표시줄 아이콘 표시 여부
    public bool RunAtStartup { get; set; } = true;           // Windows 시작 시 자동 실행 (기본 활성화)
    public bool AutoUpdateEnabled { get; set; } = true;      // GitHub Release 자동 업데이트 활성화 여부
}

public sealed class AppSettingsService : IDisposable
{
    private const string StartupRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string PersonalizeRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppRegistryName = "WorkDot";

    private readonly string _settingsFilePath;

    public AppSettings Current { get; private set; } = new();

    public event Action<AppSettings>? SettingsChanged;

    public static string AppVersion
    {
        get
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            return ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v1.2.0";
        }
    }

    public AppSettingsService()
    {
        string folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WorkDot");
        Directory.CreateDirectory(folder);
        _settingsFilePath = Path.Combine(folder, "settings.json");

        Load();
        SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;
    }

    public void Load()
    {
        bool settingsFileExisted = File.Exists(_settingsFilePath);
        try
        {
            if (settingsFileExisted)
            {
                string json = File.ReadAllText(_settingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null)
                {
                    Current = Normalize(loaded);
                }
            }
        }
        catch
        {
            Current = new AppSettings();
            settingsFileExisted = false;
        }

        if (settingsFileExisted)
        {
            Current.RunAtStartup = IsStartupRegistered();
        }
        else
        {
            ApplyStartupRegistry(Current.RunAtStartup);
            Current.RunAtStartup = IsStartupRegistered();
        }
    }

    public void SaveAndApply(Action<AppSettings>? mutate = null)
    {
        mutate?.Invoke(Current);
        Current = Normalize(Current);

        ApplyStartupRegistry(Current.RunAtStartup);

        try
        {
            string json = JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_settingsFilePath, json);
        }
        catch
        {
            // Ignore IO errors
        }

        SettingsChanged?.Invoke(Current);
    }

    public void ResetToDefaults()
    {
        Current = new AppSettings();
        SaveAndApply();
    }

    public bool IsEffectiveLightTheme()
    {
        return Current.ThemeMode switch
        {
            WidgetThemeMode.Light => true,
            WidgetThemeMode.Dark => false,
            _ => IsWindowsSystemLightTheme()
        };
    }

    public static bool IsWindowsSystemLightTheme()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeRegistryPath);
            object? val = key?.GetValue("AppsUseLightTheme");
            if (val is int intVal)
            {
                return intVal != 0;
            }
        }
        catch
        {
            // Default to dark if unreadable
        }
        return false;
    }

    public static System.Windows.Media.Color ParseColorOrDefault(string? hex, string fallbackHex)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                string candidate = hex.Trim();
                if (!candidate.StartsWith('#'))
                    candidate = "#" + candidate;

                if (System.Windows.Media.ColorConverter.ConvertFromString(candidate) is System.Windows.Media.Color c)
                    return c;
            }
            catch
            {
                // Fall through
            }
        }

        return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(fallbackHex);
    }

    public static bool TryParseColor(string? hex, out System.Windows.Media.Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        try
        {
            string candidate = hex.Trim();
            if (!candidate.StartsWith('#'))
                candidate = "#" + candidate;

            if (System.Windows.Media.ColorConverter.ConvertFromString(candidate) is System.Windows.Media.Color c)
            {
                color = c;
                return true;
            }
        }
        catch
        {
            // Invalid color
        }
        return false;
    }

    private static AppSettings Normalize(AppSettings s)
    {
        s.WidgetOpacity = Math.Clamp(Math.Round(s.WidgetOpacity, 2), 0.25, 1.0);
        s.WidgetScale = Math.Clamp(Math.Round(s.WidgetScale, 2), 0.70, 3.00);
        s.CategoryFontSize = Math.Clamp(Math.Round(s.CategoryFontSize, 1), 7.0, 18.0);
        s.TimeFontSize = Math.Clamp(Math.Round(s.TimeFontSize, 1), 8.0, 22.0);
        s.StandardDailyWorkHours = Math.Clamp(Math.Round(s.StandardDailyWorkHours * 2.0, MidpointRounding.AwayFromZero) / 2.0, 4.0, 12.0);

        if (string.IsNullOrWhiteSpace(s.TimeFontFamily))
            s.TimeFontFamily = "Cascadia Mono, Consolas";
        else
            s.TimeFontFamily = s.TimeFontFamily.Trim();

        if (string.IsNullOrWhiteSpace(s.PortalHotKey) || s.PortalHotKey.Equals("Ctrl+Shift+W", StringComparison.OrdinalIgnoreCase))
            s.PortalHotKey = "Ctrl+Shift+F5";
        else
            s.PortalHotKey = s.PortalHotKey.Trim();

        if (s.WidgetLeft.HasValue && double.IsNaN(s.WidgetLeft.Value))
            s.WidgetLeft = null;
        if (s.WidgetTop.HasValue && double.IsNaN(s.WidgetTop.Value))
            s.WidgetTop = null;

        if (s.DashboardLeft.HasValue && double.IsNaN(s.DashboardLeft.Value))
            s.DashboardLeft = null;
        if (s.DashboardTop.HasValue && double.IsNaN(s.DashboardTop.Value))
            s.DashboardTop = null;
        if (s.DashboardWidth.HasValue)
            s.DashboardWidth = double.IsNaN(s.DashboardWidth.Value) ? null : Math.Clamp(Math.Round(s.DashboardWidth.Value, 1), 960.0, 4096.0);
        if (s.DashboardHeight.HasValue)
            s.DashboardHeight = double.IsNaN(s.DashboardHeight.Value) ? null : Math.Clamp(Math.Round(s.DashboardHeight.Value, 1), 650.0, 2560.0);

        if (!TryParseColor(s.WorkingColorHex, out _))
            s.WorkingColorHex = "#10B981";
        else if (!s.WorkingColorHex.StartsWith('#'))
            s.WorkingColorHex = "#" + s.WorkingColorHex.Trim();

        if (!TryParseColor(s.OffWorkColorHex, out _))
            s.OffWorkColorHex = "#EF4444";
        else if (!s.OffWorkColorHex.StartsWith('#'))
            s.OffWorkColorHex = "#" + s.OffWorkColorHex.Trim();

        return s;
    }

    private static bool IsStartupRegistered()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, false);
            string? val = key?.GetValue(AppRegistryName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyStartupRegistry(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, true);
            if (key == null)
                return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(AppRegistryName, $"\"{exePath}\"");
                }
            }
            else
            {
                if (key.GetValue(AppRegistryName) != null)
                {
                    key.DeleteValue(AppRegistryName, false);
                }
            }
        }
        catch
        {
            // Ignore registry permission errors
        }
    }

    private void OnSystemUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (Current.ThemeMode == WidgetThemeMode.System)
        {
            SettingsChanged?.Invoke(Current);
        }
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
    }
}

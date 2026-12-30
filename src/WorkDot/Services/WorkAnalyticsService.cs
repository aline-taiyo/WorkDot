using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WorkDot.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum WorkDayKind
{
    Workday,
    Weekend,
    PublicHoliday,
    CompanyHoliday, // 지정휴일 / 놀금 / 전사휴무 / 창립기념일 등
    FullLeave,      // 연차 / 종일 휴가 (8h 인정)
    HalfLeave,      // 오전/오후 반차 (4h 인정)
    QuarterLeave    // 반반차 (2h 인정)
}

public sealed record CalendarEventItem(
    string Date,
    string Title,
    string EventType,
    string CalendarName,
    string CalendarScope,
    bool AllDay);

public sealed record RawAttendanceDayItem(
    string Date,
    string? ClockIn,
    string? ClockOut,
    double WorkedMinutes,
    bool IsHoliday,
    string? HolidayName,
    string? LeaveLabel,
    string? StatusLabel,
    double LeaveMinutes = 0,
    double UnApprovedOvertimeMinutes = 0);

public sealed class MonthRawCache
{
    public string YearMonth { get; set; } = string.Empty;
    public DateTime FetchedAt { get; set; } = DateTime.MinValue;
    public string? UserName { get; set; }
    public string? WorkGroupName { get; set; }
    public string? OvertimeRecognizeType { get; set; }
    public double? OfficialMinRequiredMinutes { get; set; }
    public double? OfficialUnApprovedOvertimeMinutes { get; set; }
    public int? OfficialTotalWorkingDays { get; set; }
    public string AttendanceSource { get; set; } = "none";
    public string CalendarSource { get; set; } = "none";
    public List<CalendarEventItem> CalendarEvents { get; set; } = [];
    public List<RawAttendanceDayItem> AttendanceDays { get; set; } = [];
}

public sealed class ManualDayOverride
{
    public WorkDayKind Kind { get; set; }
    public string? Label { get; set; }
    public double? CustomWorkedMinutes { get; set; }
}

public sealed class WorkHistoryStorage
{
    public Dictionary<string, MonthRawCache> Months { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, ManualDayOverride> ManualOverrides { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, RawAttendanceDayItem> LocalDailyRecords { get; set; } = new(StringComparer.Ordinal);
}

public sealed record DailyWorkRecord(
    DateOnly Date,
    WorkDayKind Kind,
    string? SpecialLabel,
    IReadOnlyList<CalendarEventItem> CalendarEvents,
    string? ClockInText,
    string? ClockOutText,
    double ActualWorkedMinutes,
    double CreditedLeaveMinutes,
    double StandardTargetMinutes,
    bool IsToday,
    bool IsPast,
    bool IsFuture,
    bool IsManualOverride)
{
    public double EffectiveWorkedMinutes => ActualWorkedMinutes + CreditedLeaveMinutes;
    public bool IsNonWorkingHoliday => Kind is WorkDayKind.Weekend or WorkDayKind.PublicHoliday or WorkDayKind.CompanyHoliday;
    public bool IsStandardWorkday => !IsNonWorkingHoliday;
    public string IsoDate => Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public string DayOfWeekKo => Date.DayOfWeek switch
    {
        DayOfWeek.Monday => "월",
        DayOfWeek.Tuesday => "화",
        DayOfWeek.Wednesday => "수",
        DayOfWeek.Thursday => "목",
        DayOfWeek.Friday => "금",
        DayOfWeek.Saturday => "토",
        DayOfWeek.Sunday => "일",
        _ => ""
    };

    public string KindBadgeText => Kind switch
    {
        WorkDayKind.CompanyHoliday => string.IsNullOrWhiteSpace(SpecialLabel) ? "지정휴일" : SpecialLabel!,
        WorkDayKind.PublicHoliday => string.IsNullOrWhiteSpace(SpecialLabel) ? "공휴일" : SpecialLabel!,
        WorkDayKind.FullLeave => string.IsNullOrWhiteSpace(SpecialLabel) ? "연차" : SpecialLabel!,
        WorkDayKind.HalfLeave => string.IsNullOrWhiteSpace(SpecialLabel) ? "반차" : SpecialLabel!,
        WorkDayKind.QuarterLeave => string.IsNullOrWhiteSpace(SpecialLabel) ? "반반차" : SpecialLabel!,
        WorkDayKind.Weekend => "주말",
        _ => "근무일"
    };
}

public sealed record WeeklyWorkSummary(
    int WeekIndex,
    DateOnly StartDate,
    DateOnly EndDate,
    bool IsCurrentWeek,
    bool IsFutureWeek,
    int StandardWorkingDays,
    int HolidayOrOffDayCount,
    double TargetMinutes,
    double ActualWorkedMinutes,
    double CreditedLeaveMinutes,
    double EffectiveWorkedMinutes,
    double RemainingMinutes,
    double ProjectedTotalMinutes,
    double OvertimeMinutes,
    IReadOnlyList<DailyWorkRecord> Days)
{
    public string Title => $"{WeekIndex}주차";
    public string RangeLabel => $"{StartDate:MM/dd} ~ {EndDate:MM/dd}";
    public double ProgressRatio => TargetMinutes > 0 ? Math.Clamp(EffectiveWorkedMinutes / TargetMinutes, 0.0, 1.5) : 0.0;
}

public sealed record HolidayListEntry(
    DateOnly Date,
    string DayOfWeekKo,
    WorkDayKind Kind,
    string Title,
    string SourceLabel);

public sealed record MonthlyWorkReport(
    int Year,
    int Month,
    DateTime CalculatedAt,
    DateTime? LastSyncedAt,
    bool HasCalendarData,
    bool HasAttendanceData,
    string CalendarSourceLabel,
    string AttendanceSourceLabel,
    string? UserName,
    double StandardDailyMinutes,
    int TotalWorkingDays,
    int PublicHolidayCount,
    int CompanyHolidayCount,
    double LeaveDaysCount,
    double MonthlyTargetMinutes,
    double TotalActualWorkedMinutes,
    double TotalCreditedLeaveMinutes,
    double TotalEffectiveWorkedMinutes,
    double RemainingTargetMinutes,
    double IdealCumulativeMinutesToToday,
    double SurplusOrDeficitMinutes,
    double ProgressRatio,
    int ElapsedWorkingDays,
    double RemainingWorkingDaysAfterToday,
    bool IsTodayActiveWorkingDay,
    bool IsTargetAchieved,
    double TodayWorkedMinutes,
    double RecommendedDailyAverageMinutes,
    double TodayRemainingRecommendedMinutes,
    DateTime? EstimatedClockOutToday,
    double FutureDailyAverageIfClockOutNowMinutes,
    double HistoricalDailyAverageMinutes,
    double ProjectedMonthEndAtCurrentPaceMinutes,
    WeeklyWorkSummary? CurrentWeek,
    IReadOnlyList<WeeklyWorkSummary> Weeks,
    IReadOnlyList<DailyWorkRecord> Days,
    IReadOnlyList<HolidayListEntry> HolidaysAndLeaves,
    int ManualOverrideCount = 0,
    double UnApprovedOvertimeMinutes = 0)
{
    public string YearMonth => $"{Year:D4}-{Month:D2}";
    public string MonthTitle => $"{Year}년 {Month}월";
}

/// <summary>
/// 다우오피스 캘린더(공휴일·놀금/지정휴일·연차/반차)와 월간/실시간 근태 데이터를 결합하여
/// 주간·월간 누적 근무시간, 현재 시각 기준 앞으로의 하루 평균 필요 근무시간, 미래 추이 예측 데이터를 계산합니다.
/// </summary>
public sealed class WorkAnalyticsService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex CompanyHolidayRegex = new(
        @"(놀금|지정\s*휴일|전사\s*휴무|회사\s*휴무|사내\s*휴일|창립\s*기념일|패밀리\s*데이|리프레시\s*데이|refresh\s*day|단체\s*휴무|공동\s*연차|임시\s*휴무|쉬는\s*날|휴무일|전사\s*휴일)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PublicHolidayRegex = new(
        @"(신정|설날|설\s*연휴|삼일절|3[·.]1절|어린이날|부처님\s*오신\s*날|석가탄신일|현충일|광복절|추석|개천절|한글날|성탄절|크리스마스|대체\s*공휴일|임시\s*공휴일|공휴일|선거일|근로자의\s*날|노동절)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex QuarterLeaveRegex = new(
        @"(반반차|2시간\s*휴가|2시간\s*연차)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HalfLeaveRegex = new(
        @"(오전\s*반차|오후\s*반차|반차|반일\s*휴가)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FullLeaveRegex = new(
        @"(연차|월차|연차휴가|포상\s*휴가|경조\s*휴가|대체\s*휴가|리프레시\s*휴가|여름\s*휴가|하계\s*휴가|동계\s*휴가|병가|특별\s*휴가|출산\s*휴가|배우자\s*출산|휴가)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 다우오피스 캘린더 동기화 전/오프라인 시 폴백용 한국 법정 공휴일 테이블 (2025~2027)
    private static readonly Dictionary<string, string> FallbackKoreaHolidays = new(StringComparer.Ordinal)
    {
        // 2025
        ["2025-01-01"] = "신정",
        ["2025-01-27"] = "임시공휴일",
        ["2025-01-28"] = "설날 연휴",
        ["2025-01-29"] = "설날",
        ["2025-01-30"] = "설날 연휴",
        ["2025-03-01"] = "삼일절",
        ["2025-03-03"] = "삼일절 대체공휴일",
        ["2025-05-05"] = "어린이날·부처님오신날",
        ["2025-05-06"] = "대체공휴일",
        ["2025-06-03"] = "대통령 선거일",
        ["2025-06-06"] = "현충일",
        ["2025-08-15"] = "광복절",
        ["2025-10-03"] = "개천절",
        ["2025-10-05"] = "추석 연휴",
        ["2025-10-06"] = "추석",
        ["2025-10-07"] = "추석 연휴",
        ["2025-10-08"] = "추석 대체공휴일",
        ["2025-10-09"] = "한글날",
        ["2025-12-25"] = "성탄절",
        // 2026
        ["2026-01-01"] = "신정",
        ["2026-02-16"] = "설날 연휴",
        ["2026-02-17"] = "설날",
        ["2026-02-18"] = "설날 연휴",
        ["2026-03-01"] = "삼일절",
        ["2026-03-02"] = "삼일절 대체공휴일",
        ["2026-05-05"] = "어린이날",
        ["2026-05-24"] = "부처님오신날",
        ["2026-05-25"] = "부처님오신날 대체공휴일",
        ["2026-06-03"] = "전국동시지방선거",
        ["2026-06-06"] = "현충일",
        ["2026-08-15"] = "광복절",
        ["2026-08-17"] = "광복절 대체공휴일",
        ["2026-09-24"] = "추석 연휴",
        ["2026-09-25"] = "추석",
        ["2026-09-26"] = "추석 연휴",
        ["2026-10-03"] = "개천절",
        ["2026-10-05"] = "개천절 대체공휴일",
        ["2026-10-09"] = "한글날",
        ["2026-12-25"] = "성탄절",
        // 2027
        ["2027-01-01"] = "신정",
        ["2027-02-06"] = "설날 연휴",
        ["2027-02-07"] = "설날",
        ["2027-02-08"] = "설날 연휴",
        ["2027-02-09"] = "설날 대체공휴일",
        ["2027-03-01"] = "삼일절",
        ["2027-05-05"] = "어린이날",
        ["2027-05-13"] = "부처님오신날",
        ["2027-06-06"] = "현충일",
        ["2027-08-15"] = "광복절",
        ["2027-08-16"] = "광복절 대체공휴일",
        ["2027-09-14"] = "추석 연휴",
        ["2027-09-15"] = "추석",
        ["2027-09-16"] = "추석 연휴",
        ["2027-10-03"] = "개천절",
        ["2027-10-04"] = "개천절 대체공휴일",
        ["2027-10-09"] = "한글날",
        ["2027-10-11"] = "한글날 대체공휴일",
        ["2027-12-25"] = "성탄절",
        ["2027-12-27"] = "성탄절 대체공휴일"
    };

    private readonly DaouAttendanceService _attendanceService;
    private readonly AppSettingsService _settingsService;
    private readonly string _storageFilePath;
    private readonly object _syncLock = new();

    private WorkHistoryStorage _storage = new();

    public event Action? DataChanged;

    public WorkAnalyticsService(DaouAttendanceService attendanceService, AppSettingsService settingsService)
    {
        _attendanceService = attendanceService;
        _settingsService = settingsService;
        _storageFilePath = Path.Combine(attendanceService.AppDataFolder, "work-history-cache.json");

        LoadStorage();

        _attendanceService.DashboardDataReceived += OnDashboardDataReceived;
        _attendanceService.SnapshotChanged += OnSnapshotChanged;
    }

    private void LoadStorage()
    {
        try
        {
            if (File.Exists(_storageFilePath))
            {
                string json = File.ReadAllText(_storageFilePath);
                var loaded = JsonSerializer.Deserialize<WorkHistoryStorage>(json, JsonOpts);
                if (loaded != null)
                {
                    _storage = loaded;
                    _storage.Months ??= new(StringComparer.Ordinal);
                    _storage.ManualOverrides ??= new(StringComparer.Ordinal);
                    _storage.LocalDailyRecords ??= new(StringComparer.Ordinal);
                }
            }
        }
        catch
        {
            _storage = new WorkHistoryStorage();
        }
    }

    private void SaveStorage()
    {
        try
        {
            Directory.CreateDirectory(_attendanceService.AppDataFolder);
            string json = JsonSerializer.Serialize(_storage, JsonOpts);
            File.WriteAllText(_storageFilePath, json);
        }
        catch
        {
            // Ignore file lock / IO issues
        }
    }

    private void OnSnapshotChanged(AttendanceSnapshot snapshot)
    {
        // 오늘 실근무 이력을 로컬에도 누적 보존하여 오프라인/API 미지원 시에도 일별 기록이 쌓이도록 유지
        if (!snapshot.HasClockedInToday)
            return;

        DateTime now = DateTime.Now;
        double workedMin = snapshot.GetWorkingElapsedSpanExcludingBreaks(now)?.TotalMinutes ?? 0;
        string todayIso = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        lock (_syncLock)
        {
            _storage.LocalDailyRecords.TryGetValue(todayIso, out var existing);
            double bestMin = Math.Max(workedMin, existing?.WorkedMinutes ?? 0);
            _storage.LocalDailyRecords[todayIso] = new RawAttendanceDayItem(
                todayIso,
                AttendanceSnapshot.FormatClockTimeHm(snapshot.ClockInTimeText) is var ci && ci != "--:--" ? ci : existing?.ClockIn,
                snapshot.Status == WorkStatusKind.OffWork && AttendanceSnapshot.FormatClockTimeHm(snapshot.ClockOutTimeText) is var co && co != "--:--" ? co : existing?.ClockOut,
                Math.Round(bestMin, 1),
                false,
                null,
                null,
                snapshot.StatusLabel);
            SaveStorage();
        }

        DataChanged?.Invoke();
    }

    private void OnDashboardDataReceived(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return;

        try
        {
            try
            {
                Directory.CreateDirectory(_attendanceService.AppDataFolder);
                File.WriteAllText(Path.Combine(_attendanceService.AppDataFolder, "dashboard-sync-debug.json"), json);
            }
            catch
            {
                // Ignore debug dump error
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string yearMonth = root.TryGetProperty("yearMonth", out var ymProp)
                ? (ymProp.GetString() ?? DateTime.Today.ToString("yyyy-MM", CultureInfo.InvariantCulture))
                : DateTime.Today.ToString("yyyy-MM", CultureInfo.InvariantCulture);

            string? userName = root.TryGetProperty("userName", out var unProp) && unProp.ValueKind == JsonValueKind.String
                ? unProp.GetString()
                : null;
            string attendanceSource = root.TryGetProperty("attendanceSource", out var asProp) && asProp.ValueKind == JsonValueKind.String
                ? (asProp.GetString() ?? "none")
                : "none";
            string calendarSource = root.TryGetProperty("calendarSource", out var csProp) && csProp.ValueKind == JsonValueKind.String
                ? (csProp.GetString() ?? "none")
                : "none";

            var calEvents = new List<CalendarEventItem>();
            if (root.TryGetProperty("calendarEvents", out var ceProp) && ceProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ceProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string date = GetStr(item, "date") ?? "";
                    string title = GetStr(item, "title") ?? "";
                    if (string.IsNullOrWhiteSpace(date) || string.IsNullOrWhiteSpace(title)) continue;
                    calEvents.Add(new CalendarEventItem(
                        date,
                        title,
                        GetStr(item, "eventType") ?? "allday",
                        GetStr(item, "calendarName") ?? "",
                        GetStr(item, "calendarScope") ?? "personal",
                        item.TryGetProperty("allDay", out var ad) && ad.ValueKind == JsonValueKind.True));
                }
            }

            var attDays = new List<RawAttendanceDayItem>();
            if (root.TryGetProperty("attendanceDays", out var adProp) && adProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in adProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string date = GetStr(item, "date") ?? "";
                    if (string.IsNullOrWhiteSpace(date)) continue;
                    double mins = 0;
                    if (item.TryGetProperty("workedMinutes", out var wmProp) && wmProp.ValueKind == JsonValueKind.Number)
                    {
                        mins = wmProp.GetDouble();
                    }
                    double leaveMins = 0;
                    if (item.TryGetProperty("leaveMinutes", out var lmProp) && lmProp.ValueKind == JsonValueKind.Number)
                    {
                        leaveMins = lmProp.GetDouble();
                    }
                    double unApprovedOtMins = 0;
                    if (item.TryGetProperty("unApprovedOvertimeMinutes", out var uotProp) && uotProp.ValueKind == JsonValueKind.Number)
                    {
                        unApprovedOtMins = uotProp.GetDouble();
                    }
                    attDays.Add(new RawAttendanceDayItem(
                        date,
                        GetStr(item, "clockIn"),
                        GetStr(item, "clockOut"),
                        mins,
                        item.TryGetProperty("isHoliday", out var ihProp) && ihProp.ValueKind == JsonValueKind.True,
                        GetStr(item, "holidayName"),
                        GetStr(item, "leaveLabel"),
                        GetStr(item, "statusLabel"),
                        leaveMins,
                        unApprovedOtMins));
                }
            }

            string? workGroupName = null;
            string? otRecognizeType = null;
            double? officialMinReq = null;
            double? officialUnApprovedOt = null;
            int? officialWorkingDays = null;
            if (root.TryGetProperty("dopRecordSummary", out var drs) && drs.ValueKind == JsonValueKind.Object)
            {
                workGroupName = GetStr(drs, "workGroupName");
                otRecognizeType = GetStr(drs, "overtimeRecognizeType");
                if (drs.TryGetProperty("minRequiredWorkingMinutes", out var mrProp) && mrProp.ValueKind == JsonValueKind.Number)
                    officialMinReq = mrProp.GetDouble();
                if (drs.TryGetProperty("unApprovedOvertimeMinutes", out var uotSumProp) && uotSumProp.ValueKind == JsonValueKind.Number)
                    officialUnApprovedOt = uotSumProp.GetDouble();
                if (drs.TryGetProperty("totalWorkingDays", out var wdProp) && wdProp.ValueKind == JsonValueKind.Number)
                    officialWorkingDays = wdProp.GetInt32();
            }

            lock (_syncLock)
            {
                _storage.Months.TryGetValue(yearMonth, out var prev);
                var next = new MonthRawCache
                {
                    YearMonth = yearMonth,
                    FetchedAt = DateTime.Now,
                    UserName = userName ?? prev?.UserName,
                    WorkGroupName = workGroupName ?? prev?.WorkGroupName,
                    OvertimeRecognizeType = otRecognizeType ?? prev?.OvertimeRecognizeType,
                    OfficialMinRequiredMinutes = officialMinReq ?? prev?.OfficialMinRequiredMinutes,
                    OfficialUnApprovedOvertimeMinutes = officialUnApprovedOt ?? prev?.OfficialUnApprovedOvertimeMinutes,
                    OfficialTotalWorkingDays = officialWorkingDays ?? prev?.OfficialTotalWorkingDays,
                    AttendanceSource = attendanceSource != "none" ? attendanceSource : (prev?.AttendanceSource ?? "none"),
                    CalendarSource = calendarSource != "none" ? calendarSource : (prev?.CalendarSource ?? "none"),
                    CalendarEvents = calEvents.Count > 0 ? calEvents : (prev?.CalendarEvents ?? []),
                    AttendanceDays = attDays.Count > 0 ? attDays : (prev?.AttendanceDays ?? [])
                };
                _storage.Months[yearMonth] = next;
                SaveStorage();
            }

            DataChanged?.Invoke();
        }
        catch
        {
            // Ignore malformed payload
        }
    }

    private static string? GetStr(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            string? val = prop.GetString();
            return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
        }
        return null;
    }

    public Task<bool> SyncMonthAsync(int year, int month, bool isUserAction = false)
    {
        string ym = $"{year:D4}-{month:D2}";
        return _attendanceService.RequestDashboardSyncAsync(ym, isUserAction);
    }

    public void SetManualDayOverride(DateOnly date, WorkDayKind? kind, string? label = null)
    {
        string key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (_syncLock)
        {
            if (kind == null)
            {
                _storage.ManualOverrides.Remove(key);
            }
            else
            {
                _storage.ManualOverrides[key] = new ManualDayOverride
                {
                    Kind = kind.Value,
                    Label = label
                };
            }
            SaveStorage();
        }
        DataChanged?.Invoke();
    }

    public void ClearManualOverridesForMonth(int year, int month)
    {
        string prefix = $"{year:D4}-{month:D2}-";
        bool removed = false;
        lock (_syncLock)
        {
            var keys = _storage.ManualOverrides.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var k in keys)
            {
                _storage.ManualOverrides.Remove(k);
                removed = true;
            }
            if (removed)
            {
                SaveStorage();
            }
        }
        if (removed)
        {
            DataChanged?.Invoke();
        }
    }

    public MonthlyWorkReport BuildMonthlyReport(int year, int month, DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        DateOnly today = DateOnly.FromDateTime(now);
        string ym = $"{year:D4}-{month:D2}";

        MonthRawCache? rawMonth;
        Dictionary<string, ManualDayOverride> overridesCopy;
        Dictionary<string, RawAttendanceDayItem> localRecordsCopy;

        lock (_syncLock)
        {
            _storage.Months.TryGetValue(ym, out rawMonth);
            overridesCopy = new Dictionary<string, ManualDayOverride>(_storage.ManualOverrides, StringComparer.Ordinal);
            localRecordsCopy = new Dictionary<string, RawAttendanceDayItem>(_storage.LocalDailyRecords, StringComparer.Ordinal);
        }

        double stdDailyMin = (rawMonth?.OfficialMinRequiredMinutes is > 0 && rawMonth?.OfficialTotalWorkingDays is > 0)
            ? Math.Round(rawMonth.OfficialMinRequiredMinutes.Value / rawMonth.OfficialTotalWorkingDays.Value, 1)
            : Math.Clamp(_settingsService.Current.StandardDailyWorkHours, 4.0, 12.0) * 60.0;

        var calEventsByDate = new Dictionary<string, List<CalendarEventItem>>(StringComparer.Ordinal);
        if (rawMonth?.CalendarEvents != null)
        {
            foreach (var ev in rawMonth.CalendarEvents)
            {
                if (!calEventsByDate.TryGetValue(ev.Date, out var list))
                {
                    list = [];
                    calEventsByDate[ev.Date] = list;
                }
                list.Add(ev);
            }
        }

        var rawAttByDate = new Dictionary<string, RawAttendanceDayItem>(StringComparer.Ordinal);
        if (rawMonth?.AttendanceDays != null)
        {
            foreach (var ad in rawMonth.AttendanceDays)
            {
                rawAttByDate[ad.Date] = ad;
            }
        }

        bool hasCalendarData = rawMonth != null &&
                               (rawMonth.CalendarSource != "none" || (rawMonth.CalendarEvents?.Count ?? 0) > 0);
        bool hasAnyCalendarHolidayInMonth = rawMonth?.CalendarEvents?.Any(e =>
            e.CalendarScope is "holiday" or "company" ||
            e.EventType.Equals("holiday", StringComparison.OrdinalIgnoreCase) ||
            PublicHolidayRegex.IsMatch(e.Title) ||
            CompanyHolidayRegex.IsMatch(e.Title)) == true;

        bool hasAttendanceData = rawMonth != null &&
                                 (rawMonth.AttendanceSource != "none" || (rawMonth.AttendanceDays?.Count ?? 0) > 0);

        int daysInMonth = DateTime.DaysInMonth(year, month);
        var snapshot = _attendanceService.CurrentSnapshot;
        bool hasTodayLiveSnapshot = snapshot.UpdatedAt.Date == now.Date && snapshot.HasClockedInToday;
        double liveTodayMinutes = hasTodayLiveSnapshot
            ? (snapshot.GetWorkingElapsedSpanExcludingBreaks(now)?.TotalMinutes ?? 0.0)
            : 0.0;

        var dailyRecords = new List<DailyWorkRecord>(daysInMonth);
        var holidayList = new List<HolidayListEntry>();

        for (int dayNum = 1; dayNum <= daysInMonth; dayNum++)
        {
            var date = new DateOnly(year, month, dayNum);
            string iso = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool isWeekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            bool isToday = date == today;
            bool isPast = date < today;
            bool isFuture = date > today;

            calEventsByDate.TryGetValue(iso, out var dayCalEvents);
            dayCalEvents ??= [];
            rawAttByDate.TryGetValue(iso, out var rawAtt);
            localRecordsCopy.TryGetValue(iso, out var localAtt);

            var (kind, specialLabel, sourceLabel, isManual) = ClassifyDay(
                date,
                iso,
                isWeekend,
                dayCalEvents,
                rawAtt,
                overridesCopy.TryGetValue(iso, out var manual) ? manual : null,
                allowFallbackKoreaHolidays: !hasAnyCalendarHolidayInMonth);

            double standardTargetMin = (kind is WorkDayKind.Weekend or WorkDayKind.PublicHoliday or WorkDayKind.CompanyHoliday)
                ? 0.0
                : stdDailyMin;

            double creditedLeaveMin = (rawAtt != null && rawAtt.LeaveMinutes > 0 && !isManual)
                ? rawAtt.LeaveMinutes
                : kind switch
                {
                    WorkDayKind.FullLeave => stdDailyMin,
                    WorkDayKind.HalfLeave => stdDailyMin * 0.5,
                    WorkDayKind.QuarterLeave => stdDailyMin * 0.25,
                    _ => 0.0
                };

            string? clockIn = rawAtt?.ClockIn ?? localAtt?.ClockIn;
            string? clockOut = rawAtt?.ClockOut ?? localAtt?.ClockOut;
            double workedMinutes = Math.Max(rawAtt?.WorkedMinutes ?? 0.0, localAtt?.WorkedMinutes ?? 0.0);

            // If API only returned clockIn & clockOut without workedMinutes, estimate excluding standard 12:00~13:00 lunch
            if (workedMinutes <= 0 && !string.IsNullOrWhiteSpace(clockIn) && !string.IsNullOrWhiteSpace(clockOut))
            {
                workedMinutes = EstimateMinutesFromClockInOut(clockIn, clockOut);
            }

            // 수동 연차(8h) 시뮬레이션 적용 시 기존 실근무에 +8h 중복 합산되지 않도록 대체 처리
            if (isManual && kind == WorkDayKind.FullLeave)
            {
                workedMinutes = 0.0;
            }

            // Live overlay for TODAY so every metric ticks in real time as of current time!
            if (isToday && hasTodayLiveSnapshot)
            {
                string liveIn = AttendanceSnapshot.FormatClockTimeHm(snapshot.ClockInTimeText);
                if (liveIn != "--:--") clockIn = liveIn;

                if (snapshot.Status == WorkStatusKind.OffWork)
                {
                    string liveOut = AttendanceSnapshot.FormatClockTimeHm(snapshot.ClockOutTimeText);
                    if (liveOut != "--:--") clockOut = liveOut;
                }
                else
                {
                    clockOut = null;
                }

                workedMinutes = Math.Max(liveTodayMinutes, rawAtt?.WorkedMinutes ?? 0.0);
                // When currently working/break, live elapsed is authoritative
                if (snapshot.Status is WorkStatusKind.Working or WorkStatusKind.Break)
                {
                    workedMinutes = liveTodayMinutes;
                }
            }

            if (isFuture)
            {
                workedMinutes = 0.0;
                clockIn = null;
                clockOut = null;
            }

            // Future leave only counts toward credited leave when calculating remaining load (or we track it separately);
            // Notice: for "이번달 내가 얼마나 일했고", ONLY past & today leave should be counted as already accrued,
            // while future leave reduces remaining working days! Let's handle that cleanly:
            double effectiveCreditedNow = isFuture ? 0.0 : creditedLeaveMin;

            var record = new DailyWorkRecord(
                date,
                kind,
                specialLabel,
                dayCalEvents,
                clockIn,
                clockOut,
                Math.Round(workedMinutes, 1),
                Math.Round(effectiveCreditedNow, 1),
                standardTargetMin,
                isToday,
                isPast,
                isFuture,
                isManual);

            dailyRecords.Add(record);

            if (kind is WorkDayKind.PublicHoliday or WorkDayKind.CompanyHoliday or WorkDayKind.FullLeave or WorkDayKind.HalfLeave or WorkDayKind.QuarterLeave)
            {
                holidayList.Add(new HolidayListEntry(
                    date,
                    record.DayOfWeekKo,
                    kind,
                    record.KindBadgeText,
                    sourceLabel));
            }
        }

        // Aggregate Month Totals
        int totalWorkingDays = dailyRecords.Count(d => d.IsStandardWorkday);
        int publicHolidayCount = dailyRecords.Count(d => d.Kind == WorkDayKind.PublicHoliday);
        int companyHolidayCount = dailyRecords.Count(d => d.Kind == WorkDayKind.CompanyHoliday);
        double leaveDaysCount = dailyRecords.Sum(d => d.Kind switch
        {
            WorkDayKind.FullLeave => 1.0,
            WorkDayKind.HalfLeave => 0.5,
            WorkDayKind.QuarterLeave => 0.25,
            _ => 0.0
        });

        double monthlyTargetMinutes = totalWorkingDays * stdDailyMin;

        // Future scheduled leaves credit hours automatically toward monthly target:
        double futureScheduledLeaveMinutes = dailyRecords
            .Where(d => d.IsFuture)
            .Sum(d => d.Kind switch
            {
                WorkDayKind.FullLeave => stdDailyMin,
                WorkDayKind.HalfLeave => stdDailyMin * 0.5,
                WorkDayKind.QuarterLeave => stdDailyMin * 0.25,
                _ => 0.0
            });

        double totalActualWorked = dailyRecords.Sum(d => d.ActualWorkedMinutes);
        double totalCreditedLeaveSoFar = dailyRecords.Sum(d => d.CreditedLeaveMinutes);
        double totalEffectiveWorked = totalActualWorked + totalCreditedLeaveSoFar;

        // Remaining actual work hours needed after accounting for future scheduled leaves
        double remainingTargetMinutes = Math.Max(0.0, monthlyTargetMinutes - totalEffectiveWorked - futureScheduledLeaveMinutes);
        bool isTargetAchieved = remainingTargetMinutes <= 0.5;

        // Today & Future Remaining Working Days Calculation
        var todayRec = dailyRecords.FirstOrDefault(d => d.IsToday);
        bool isCurrentMonth = (year == today.Year && month == today.Month);
        bool isPastMonth = (year < today.Year || (year == today.Year && month < today.Month));

        bool isTodayClockedOut = snapshot.UpdatedAt.Date == now.Date &&
                                 snapshot.Status == WorkStatusKind.OffWork &&
                                 snapshot.HasClockedInToday &&
                                 !string.IsNullOrWhiteSpace(snapshot.ClockOutTimeText);

        bool isTodayActiveWorkingDay = isCurrentMonth &&
                                       todayRec != null &&
                                       todayRec.IsStandardWorkday &&
                                       todayRec.Kind != WorkDayKind.FullLeave &&
                                       !isTodayClockedOut;

        double todayWorkedMin = todayRec?.ActualWorkedMinutes ?? 0.0;
        double todayLeaveCreditMin = todayRec?.CreditedLeaveMinutes ?? 0.0;
        double todayEffectiveMin = todayWorkedMin + todayLeaveCreditMin;
        double todayCapacityFactor = todayRec?.Kind switch
        {
            WorkDayKind.HalfLeave => 0.5,
            WorkDayKind.QuarterLeave => 0.75,
            WorkDayKind.FullLeave => 0.0,
            _ => 1.0
        };

        // Remaining working days strictly AFTER today (subtracting weekends, holidays, 놀금, and future full/half leaves)
        double remainingDaysAfterToday = dailyRecords
            .Where(d => d.IsFuture && d.IsStandardWorkday)
            .Sum(d => d.Kind switch
            {
                WorkDayKind.FullLeave => 0.0,
                WorkDayKind.HalfLeave => 0.5,
                WorkDayKind.QuarterLeave => 0.75,
                _ => 1.0
            });

        // Optimal Real-Time Daily Average Calculation ("현재 시간 기준으로 앞으로 하루 평균 얼마 일해야 하는지")
        double recommendedDailyAvg = 0.0;
        double todayRemainingRecommended = 0.0;
        double futureDailyAvgIfClockOutNow = 0.0;

        if (!isPastMonth && !isTargetAchieved)
        {
            if (isTodayActiveWorkingDay)
            {
                double workedBeforeToday = totalEffectiveWorked - todayWorkedMin; // keep today's half-leave credit in baseline
                double remainingBeforeTodayWork = Math.Max(0.0, monthlyTargetMinutes - workedBeforeToday - futureScheduledLeaveMinutes);
                double totalRemainingCapacityDays = todayCapacityFactor + remainingDaysAfterToday;

                if (remainingDaysAfterToday <= 0.01)
                {
                    // 오늘이 이번 달 마지막 근무일!
                    recommendedDailyAvg = remainingTargetMinutes;
                    todayRemainingRecommended = remainingTargetMinutes;
                    futureDailyAvgIfClockOutNow = 0.0;
                }
                else
                {
                    double equalDailyPace = remainingBeforeTodayWork / totalRemainingCapacityDays;
                    double todayEqualShare = equalDailyPace * todayCapacityFactor;

                    if (todayWorkedMin <= todayEqualShare)
                    {
                        recommendedDailyAvg = equalDailyPace;
                        todayRemainingRecommended = Math.Max(0.0, todayEqualShare - todayWorkedMin);
                        futureDailyAvgIfClockOutNow = remainingTargetMinutes / remainingDaysAfterToday;
                    }
                    else
                    {
                        // 오늘 몫을 이미 초과 달성 -> 남은 총 시간을 내일부터 남은 근무일로 나눔 (매 분 실시간 감소!)
                        recommendedDailyAvg = remainingTargetMinutes / remainingDaysAfterToday;
                        todayRemainingRecommended = 0.0;
                        futureDailyAvgIfClockOutNow = recommendedDailyAvg;
                    }
                }
            }
            else if (remainingDaysAfterToday > 0.01)
            {
                recommendedDailyAvg = remainingTargetMinutes / remainingDaysAfterToday;
                futureDailyAvgIfClockOutNow = recommendedDailyAvg;
            }
            else
            {
                recommendedDailyAvg = remainingTargetMinutes;
            }
        }

        // Estimated clock-out time today (accounting for remaining lunch break if currently working)
        DateTime? estimatedClockOutToday = null;
        if (isTodayActiveWorkingDay &&
            todayRemainingRecommended > 0.5 &&
            snapshot.Status is WorkStatusKind.Working or WorkStatusKind.Break)
        {
            estimatedClockOutToday = ComputeEstimatedClockOut(now, todayRemainingRecommended, snapshot.BreakWindows);
        }

        // Pace comparison vs Standard 8h/day up to today
        int elapsedWorkingDays = dailyRecords.Count(d => d.IsStandardWorkday && (d.IsPast || d.IsToday));
        double idealCumulativeToToday = elapsedWorkingDays * stdDailyMin;
        // If currently working today (not yet finished), compare completed past days + proportional or full today
        double completedWorkingDaysCount = dailyRecords.Count(d => d.IsStandardWorkday && d.IsPast) +
                                           (isTodayActiveWorkingDay ? Math.Min(1.0, todayEffectiveMin / stdDailyMin) : (todayRec?.IsStandardWorkday == true ? 1.0 : 0.0));
        double surplusOrDeficit = totalEffectiveWorked - (dailyRecords.Count(d => d.IsStandardWorkday && d.IsPast) * stdDailyMin + (todayRec?.IsStandardWorkday == true ? Math.Min(stdDailyMin, todayEffectiveMin) : 0.0));
        if (isPastMonth || isTodayClockedOut)
        {
            surplusOrDeficit = totalEffectiveWorked - idealCumulativeToToday;
        }
        else if (isTodayActiveWorkingDay)
        {
            // Compare cumulative so far vs standard pace of completed past days + today so far (or vs completed past days + 8h once past 8h)
            double pastWorkingDays = dailyRecords.Count(d => d.IsStandardWorkday && d.IsPast);
            double workedPastOnly = dailyRecords.Where(d => d.IsPast).Sum(d => d.EffectiveWorkedMinutes);
            surplusOrDeficit = (workedPastOnly - pastWorkingDays * stdDailyMin) + Math.Max(0.0, todayEffectiveMin - stdDailyMin);
            if (todayWorkedMin > 0 && todayEffectiveMin < stdDailyMin && remainingDaysAfterToday <= 0.01)
            {
                surplusOrDeficit = totalEffectiveWorked - monthlyTargetMinutes;
            }
        }

        // Historical daily average (worked days with >0 actual or leave, for "현재 페이스 유지 시" forecast line)
        var completedWorkdaysWithData = dailyRecords
            .Where(d => d.IsPast && d.IsStandardWorkday && d.EffectiveWorkedMinutes > 0)
            .ToList();
        double historicalDailyAvg = completedWorkdaysWithData.Count > 0
            ? completedWorkdaysWithData.Average(d => d.EffectiveWorkedMinutes)
            : stdDailyMin;

        double projectedMonthEndAtCurrentPace = totalEffectiveWorked +
                                                futureScheduledLeaveMinutes +
                                                (isTodayActiveWorkingDay ? Math.Max(0.0, historicalDailyAvg * todayCapacityFactor - todayWorkedMin) : 0.0) +
                                                (remainingDaysAfterToday * historicalDailyAvg);

        // Weekly Breakdown (Monday-based ISO weeks within this month)
        var weeks = BuildWeeklySummaries(
            dailyRecords,
            today,
            stdDailyMin,
            recommendedDailyAvg,
            isTodayActiveWorkingDay,
            todayRemainingRecommended);

        var currentWeek = weeks.FirstOrDefault(w => w.IsCurrentWeek) ?? weeks.LastOrDefault();

        string calSourceLabel = rawMonth?.CalendarSource switch
        {
            "dop-work-calendar-api" => "다우오피스 4.0 근태 캘린더",
            "daou-calendar-api" => "다우오피스 캘린더 연동",
            _ => "법정 공휴일 기본값 (동기화 대기)"
        };

        string attSourceLabel = rawMonth?.AttendanceSource switch
        {
            "dop-work-calendar-api" => !string.IsNullOrWhiteSpace(rawMonth.WorkGroupName)
                ? $"다우오피스 {rawMonth.WorkGroupName}"
                : "다우오피스 4.0 월간 근태 API",
            "ehr-timeline-api" => "다우오피스 EHR 근태 API",
            "discovered-api" or "attend-api" => "다우오피스 근태 API",
            "tab-extract" => "다우오피스 근태 페이지 동기화",
            _ => hasTodayLiveSnapshot ? "실시간 위젯 기록" : "근태 동기화 대기"
        };

        double progressRatio = monthlyTargetMinutes > 0
            ? Math.Clamp(totalEffectiveWorked / monthlyTargetMinutes, 0.0, 1.5)
            : 0.0;

        double unApprovedOtTotal = rawMonth?.OfficialUnApprovedOvertimeMinutes
            ?? rawMonth?.AttendanceDays?.Sum(d => d.UnApprovedOvertimeMinutes)
            ?? 0.0;
        int manualOverrideCount = dailyRecords.Count(d => d.IsManualOverride);

        return new MonthlyWorkReport(
            year,
            month,
            now,
            rawMonth?.FetchedAt is DateTime dt && dt > DateTime.MinValue ? dt : null,
            hasCalendarData,
            hasAttendanceData || hasTodayLiveSnapshot,
            calSourceLabel,
            attSourceLabel,
            rawMonth?.UserName,
            stdDailyMin,
            totalWorkingDays,
            publicHolidayCount,
            companyHolidayCount,
            leaveDaysCount,
            monthlyTargetMinutes,
            Math.Round(totalActualWorked, 1),
            Math.Round(totalCreditedLeaveSoFar, 1),
            Math.Round(totalEffectiveWorked, 1),
            Math.Round(remainingTargetMinutes, 1),
            Math.Round(idealCumulativeToToday, 1),
            Math.Round(surplusOrDeficit, 1),
            progressRatio,
            elapsedWorkingDays,
            Math.Round(remainingDaysAfterToday, 2),
            isTodayActiveWorkingDay,
            isTargetAchieved,
            Math.Round(todayWorkedMin, 1),
            Math.Round(recommendedDailyAvg, 1),
            Math.Round(todayRemainingRecommended, 1),
            estimatedClockOutToday,
            Math.Round(futureDailyAvgIfClockOutNow, 1),
            Math.Round(historicalDailyAvg, 1),
            Math.Round(projectedMonthEndAtCurrentPace, 1),
            currentWeek,
            weeks,
            dailyRecords,
            holidayList,
            manualOverrideCount,
            Math.Round(unApprovedOtTotal, 1));
    }

    private static (WorkDayKind Kind, string? Label, string SourceLabel, bool IsManual) ClassifyDay(
        DateOnly date,
        string iso,
        bool isWeekend,
        List<CalendarEventItem> calEvents,
        RawAttendanceDayItem? rawAtt,
        ManualDayOverride? manual,
        bool allowFallbackKoreaHolidays)
    {
        if (manual != null)
        {
            return (manual.Kind, manual.Label, "사용자 지정", true);
        }

        if (isWeekend)
        {
            // Still surface public holiday name if it falls on a weekend
            var holEv = calEvents.FirstOrDefault(e => e.CalendarScope == "holiday" || e.EventType == "holiday");
            return (WorkDayKind.Weekend, holEv?.Title, "주말", false);
        }

        // 1. Check DaouOffice 4.0 exact LeaveMinutes first (e.g. DaouOffice marks 4h half-day leave with title="연차", leaveHours=14400)
        if (rawAtt != null && rawAtt.LeaveMinutes > 0)
        {
            if (rawAtt.LeaveMinutes >= 420)
                return (WorkDayKind.FullLeave, rawAtt.LeaveLabel ?? "연차", "다우오피스 근태", false);
            if (rawAtt.LeaveMinutes >= 180)
                return (WorkDayKind.HalfLeave, rawAtt.LeaveLabel ?? "반차(4h)", "다우오피스 근태", false);
            return (WorkDayKind.QuarterLeave, rawAtt.LeaveLabel ?? $"휴가({rawAtt.LeaveMinutes / 60.0:0.#}h)", "다우오피스 근태", false);
        }

        // 2. Check DaouOffice Calendar Events first (highest priority — captures 놀금, 지정휴일, 공휴일, 연차/반차!)
        // 1a. Company Designated Holiday (놀금 / 지정휴일 / 창립기념일 / 전사휴무)
        foreach (var ev in calEvents)
        {
            if (CompanyHolidayRegex.IsMatch(ev.Title))
            {
                return (WorkDayKind.CompanyHoliday, ev.Title, $"캘린더({ev.CalendarName})", false);
            }
        }

        // 1b. Public Holiday from DaouOffice Calendar
        foreach (var ev in calEvents)
        {
            if (ev.CalendarScope == "holiday" ||
                ev.EventType.Equals("holiday", StringComparison.OrdinalIgnoreCase) ||
                PublicHolidayRegex.IsMatch(ev.Title))
            {
                return (WorkDayKind.PublicHoliday, ev.Title, string.IsNullOrWhiteSpace(ev.CalendarName) ? "다우오피스 공휴일" : $"캘린더({ev.CalendarName})", false);
            }
        }

        // 1c. Company calendar all-day holiday keywords
        foreach (var ev in calEvents)
        {
            if (ev.CalendarScope == "company" && ev.AllDay &&
                (ev.Title.Contains("휴무", StringComparison.Ordinal) ||
                 ev.Title.Contains("휴일", StringComparison.Ordinal) ||
                 ev.Title.Contains("휴업", StringComparison.Ordinal)))
            {
                return (WorkDayKind.CompanyHoliday, ev.Title, $"전사캘린더({ev.CalendarName})", false);
            }
        }

        // 1d. Personal Leave from DaouOffice Calendar (Quarter -> Half -> Full)
        foreach (var ev in calEvents)
        {
            if (ev.CalendarScope is "personal" or "other")
            {
                if (QuarterLeaveRegex.IsMatch(ev.Title))
                    return (WorkDayKind.QuarterLeave, ev.Title, "개인 캘린더", false);
                if (HalfLeaveRegex.IsMatch(ev.Title))
                    return (WorkDayKind.HalfLeave, ev.Title, "개인 캘린더", false);
                if (FullLeaveRegex.IsMatch(ev.Title))
                    return (WorkDayKind.FullLeave, ev.Title, "개인 캘린더", false);
            }
        }

        // 2. Check DaouOffice Attendance API Holiday / Leave flags
        if (rawAtt != null)
        {
            if (!string.IsNullOrWhiteSpace(rawAtt.HolidayName) && CompanyHolidayRegex.IsMatch(rawAtt.HolidayName))
                return (WorkDayKind.CompanyHoliday, rawAtt.HolidayName, "근태 시스템", false);

            if (rawAtt.IsHoliday)
                return (WorkDayKind.PublicHoliday, rawAtt.HolidayName ?? "휴일", "근태 시스템", false);

            string? lv = rawAtt.LeaveLabel ?? rawAtt.StatusLabel;
            if (!string.IsNullOrWhiteSpace(lv))
            {
                if (CompanyHolidayRegex.IsMatch(lv))
                    return (WorkDayKind.CompanyHoliday, lv, "근태 시스템", false);
                if (QuarterLeaveRegex.IsMatch(lv))
                    return (WorkDayKind.QuarterLeave, lv, "근태 시스템", false);
                if (HalfLeaveRegex.IsMatch(lv))
                    return (WorkDayKind.HalfLeave, lv, "근태 시스템", false);
                if (FullLeaveRegex.IsMatch(lv))
                    return (WorkDayKind.FullLeave, lv, "근태 시스템", false);
            }
        }

        // 3. Fallback statutory Korean holidays ONLY when DaouOffice calendar hasn't synced holidays yet
        if (allowFallbackKoreaHolidays && FallbackKoreaHolidays.TryGetValue(iso, out string? fallbackHol))
        {
            return (WorkDayKind.PublicHoliday, fallbackHol, "기본 공휴일", false);
        }

        return (WorkDayKind.Workday, null, "근무일", false);
    }

    private static List<WeeklyWorkSummary> BuildWeeklySummaries(
        List<DailyWorkRecord> days,
        DateOnly today,
        double stdDailyMin,
        double recommendedDailyAvg,
        bool isTodayActiveWorkingDay,
        double todayRemainingRecommended)
    {
        var weeks = new List<WeeklyWorkSummary>();
        if (days.Count == 0) return weeks;

        var currentBucket = new List<DailyWorkRecord>();
        int weekIdx = 1;

        foreach (var d in days)
        {
            // Start a new week on Monday (if bucket already has days)
            if (d.Date.DayOfWeek == DayOfWeek.Monday && currentBucket.Count > 0)
            {
                weeks.Add(CreateWeekSummary(weekIdx++, currentBucket, today, stdDailyMin, recommendedDailyAvg, isTodayActiveWorkingDay, todayRemainingRecommended));
                currentBucket = [];
            }
            currentBucket.Add(d);
        }

        if (currentBucket.Count > 0)
        {
            weeks.Add(CreateWeekSummary(weekIdx, currentBucket, today, stdDailyMin, recommendedDailyAvg, isTodayActiveWorkingDay, todayRemainingRecommended));
        }

        return weeks;
    }

    private static WeeklyWorkSummary CreateWeekSummary(
        int weekIndex,
        List<DailyWorkRecord> bucket,
        DateOnly today,
        double stdDailyMin,
        double recommendedDailyAvg,
        bool isTodayActiveWorkingDay,
        double todayRemainingRecommended)
    {
        DateOnly start = bucket[0].Date;
        DateOnly end = bucket[^1].Date;
        bool isCurrentWeek = today >= start && today <= end;
        bool isFutureWeek = start > today;

        int stdWorkingDays = bucket.Count(d => d.IsStandardWorkday);
        int holidayOffCount = bucket.Count(d => d.Kind is WorkDayKind.PublicHoliday or WorkDayKind.CompanyHoliday);
        double targetMin = stdWorkingDays * stdDailyMin;
        double actualMin = bucket.Sum(d => d.ActualWorkedMinutes);
        double leaveMin = bucket.Sum(d => d.CreditedLeaveMinutes);
        double effectiveMin = actualMin + leaveMin;
        double remainingMin = Math.Max(0.0, targetMin - effectiveMin);
        double overtimeMin = Math.Max(0.0, effectiveMin - targetMin);

        double projectedAdd = 0.0;
        foreach (var d in bucket)
        {
            if (d.IsToday && isTodayActiveWorkingDay)
            {
                projectedAdd += todayRemainingRecommended;
            }
            else if (d.IsFuture && d.IsStandardWorkday)
            {
                double leaveCredit = d.Kind switch
                {
                    WorkDayKind.FullLeave => stdDailyMin,
                    WorkDayKind.HalfLeave => stdDailyMin * 0.5,
                    WorkDayKind.QuarterLeave => stdDailyMin * 0.25,
                    _ => 0.0
                };
                double workFactor = d.Kind switch
                {
                    WorkDayKind.FullLeave => 0.0,
                    WorkDayKind.HalfLeave => 0.5,
                    WorkDayKind.QuarterLeave => 0.75,
                    _ => 1.0
                };
                projectedAdd += leaveCredit + (recommendedDailyAvg * workFactor);
            }
        }

        return new WeeklyWorkSummary(
            weekIndex,
            start,
            end,
            isCurrentWeek,
            isFutureWeek,
            stdWorkingDays,
            holidayOffCount,
            Math.Round(targetMin, 1),
            Math.Round(actualMin, 1),
            Math.Round(leaveMin, 1),
            Math.Round(effectiveMin, 1),
            Math.Round(remainingMin, 1),
            Math.Round(effectiveMin + projectedAdd, 1),
            Math.Round(overtimeMin, 1),
            bucket.AsReadOnly());
    }

    private static DateTime ComputeEstimatedClockOut(
        DateTime now,
        double remainingWorkMinutes,
        IReadOnlyList<BreakTimeWindow>? breakWindows)
    {
        var breaks = (breakWindows != null && breakWindows.Count > 0)
            ? breakWindows
            : [new BreakTimeWindow(new TimeSpan(12, 0, 0), new TimeSpan(13, 0, 0))];

        DateTime cursor = now;
        double minutesLeft = remainingWorkMinutes;

        foreach (var bw in breaks.OrderBy(b => b.Start))
        {
            DateTime bStart = now.Date.Add(bw.Start);
            DateTime bEnd = now.Date.Add(bw.End);
            if (bEnd <= cursor) continue;

            if (cursor < bStart)
            {
                double beforeBreakMin = (bStart - cursor).TotalMinutes;
                if (minutesLeft <= beforeBreakMin)
                {
                    return cursor.AddMinutes(minutesLeft);
                }
                minutesLeft -= beforeBreakMin;
                cursor = bEnd;
            }
            else if (cursor >= bStart && cursor < bEnd)
            {
                cursor = bEnd;
            }
        }

        return cursor.AddMinutes(minutesLeft);
    }

    private static double EstimateMinutesFromClockInOut(string clockIn, string clockOut)
    {
        if (!TimeSpan.TryParse(clockIn.Trim(), CultureInfo.InvariantCulture, out var inTs) ||
            !TimeSpan.TryParse(clockOut.Trim(), CultureInfo.InvariantCulture, out var outTs))
        {
            return 0.0;
        }

        if (outTs <= inTs)
            return 0.0;

        TimeSpan total = outTs - inTs;
        // Deduct standard 12:00~13:00 lunch overlap
        TimeSpan lunchStart = new(12, 0, 0);
        TimeSpan lunchEnd = new(13, 0, 0);
        TimeSpan overlapStart = inTs > lunchStart ? inTs : lunchStart;
        TimeSpan overlapEnd = outTs < lunchEnd ? outTs : lunchEnd;
        if (overlapEnd > overlapStart)
        {
            total -= (overlapEnd - overlapStart);
        }

        return Math.Max(0.0, total.TotalMinutes);
    }

    public static string FormatHoursMinutes(double totalMinutes, bool signed = false)
    {
        bool neg = totalMinutes < -0.5;
        int rounded = (int)Math.Round(Math.Abs(totalMinutes));
        int h = rounded / 60;
        int m = rounded % 60;
        string prefix = signed ? (neg ? "-" : "+") : (neg ? "-" : "");
        return $"{prefix}{h}h {m:D2}m";
    }

    public static string FormatCompactHm(double totalMinutes)
    {
        int rounded = Math.Max(0, (int)Math.Round(totalMinutes));
        int h = rounded / 60;
        int m = rounded % 60;
        return $"{h:D2}:{m:D2}";
    }

    public void Dispose()
    {
        _attendanceService.DashboardDataReceived -= OnDashboardDataReceived;
        _attendanceService.SnapshotChanged -= OnSnapshotChanged;
    }
}

const DAOU_ORIGIN = 'https://alinestudio.daouoffice.com';
const TARGET_ATTENDANCE_URL = `${DAOU_ORIGIN}/ehr/app/attend/my-attendance-status`;
const GADGET_TODAY_API = `${DAOU_ORIGIN}/api/attend/normal/gadget/today`;
const BRIDGE_PORTS = [38912, 41812, 45812, 49812];
const POLL_COMMAND_MS = 2000;
const SYNC_INTERVAL_MS = 15000;
const DASHBOARD_SYNC_INTERVAL_MS = 300000;
const KEEPALIVE_INTERVAL_MS = 20000;

let activePort = BRIDGE_PORTS[0];
let pollTimer = null;
let isPolling = false;
let isSyncing = false;
let isDashboardSyncing = false;
let isReloading = false;
let hasSyncedValidStatus = false;
let lastBridgeAppVersion = null;
let lastSyncTs = 0;
let lastDashboardSyncTs = 0;
let lastKeepaliveTs = 0;
let wasBridgeDisconnected = true;
let discoveredMonthlyApiUrl = null;

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const pad2 = (n) => String(n).padStart(2, '0');

const isLoginUrl = (url) => {
  if (!url) return false;
  const u = url.toLowerCase();
  return (
    u.includes('/login') ||
    u.includes('sso') ||
    u.includes('/auth') ||
    u.includes('/otp') ||
    u.includes('twofactor') ||
    u.includes('2fa') ||
    u.includes('mfa') ||
    u.includes('alliance-v2')
  );
};

const isAttendanceCapableUrl = (url) => {
  if (!url || isLoginUrl(url)) return false;
  const u = url.toLowerCase();
  return u.includes('/ehr/') || u.includes('/home');
};

function installWorkDotPageHook() {
  if (window.__workdotMainHookInstalled) return;
  window.__workdotMainHookInstalled = true;

  const forward = (url, data) => {
    try {
      if (!url || !data) return;
      const u = String(url).toLowerCase();
      if (
        u.includes('ehr') ||
        u.includes('attend') ||
        u.includes('timeline') ||
        u.includes('clock') ||
        u.includes('status') ||
        u.includes('calendar') ||
        u.includes('holiday') ||
        u.includes('vacation') ||
        u.includes('work')
      ) {
        window.postMessage({ __workdotMsg: 'API_DATA', url: String(url), data }, window.location.origin);
      }
    } catch {}
  };

  const origFetch = window.fetch;
  if (origFetch) {
    window.fetch = async function (...args) {
      const res = await origFetch.apply(this, args);
      try {
        const url = args[0] && args[0].url ? args[0].url : String(args[0] || '');
        res
          .clone()
          .json()
          .then((data) => forward(url, data))
          .catch(() => {});
      } catch {}
      return res;
    };
  }

  const origOpen = XMLHttpRequest.prototype.open;
  const origSend = XMLHttpRequest.prototype.send;
  XMLHttpRequest.prototype.open = function (method, url, ...rest) {
    this.__workdotUrl = url;
    return origOpen.call(this, method, url, ...rest);
  };
  XMLHttpRequest.prototype.send = function (...args) {
    this.addEventListener('load', function () {
      try {
        if (this.responseText && this.responseText.trim().startsWith('{')) {
          const data = JSON.parse(this.responseText);
          forward(this.__workdotUrl, data);
        }
      } catch {}
    });
    return origSend.apply(this, args);
  };
}

async function ensureMainWorldHook(tabId) {
  try {
    await chrome.scripting.executeScript({
      target: { tabId },
      world: 'MAIN',
      func: installWorkDotPageHook
    });
  } catch {}
}

async function bridgeFetch(path, options = {}) {
  const portsToTry = [activePort, ...BRIDGE_PORTS.filter((p) => p !== activePort)];
  let lastErr = null;

  for (const port of portsToTry) {
    try {
      const fetchOpts = {
        ...options,
        cache: 'no-store'
      };
      if (!fetchOpts.signal && typeof AbortSignal !== 'undefined' && typeof AbortSignal.timeout === 'function') {
        fetchOpts.signal = AbortSignal.timeout(3000);
      }

      const res = await fetch(`http://127.0.0.1:${port}${path}`, fetchOpts);
      if (res.headers.get('X-WorkDot-Bridge') !== '1') {
        lastErr = new Error(`Port ${port} is not WorkDot Bridge`);
        continue;
      }

      activePort = port;
      return res;
    } catch (err) {
      lastErr = err;
    }
  }
  throw lastErr || new Error('Bridge unreachable');
}

async function postProbe(probe) {
  if (!probe) return;
  try {
    await bridgeFetch('/api/probe', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(probe)
    });
  } catch {}
}

async function postCommandResult(resultPayload) {
  try {
    await bridgeFetch('/api/command-result', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(resultPayload)
    });
  } catch {}
}

async function postDashboardData(payload) {
  if (!payload) return;
  try {
    await bridgeFetch('/api/dashboard-data', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
  } catch {}
}

async function fetchJsonWithCookies(url, extraHeaders = {}) {
  try {
    const res = await fetch(url, {
      method: 'GET',
      credentials: 'include',
      redirect: 'manual',
      headers: {
        Accept: 'application/json',
        'X-Requested-With': 'XMLHttpRequest',
        ...extraHeaders
      }
    });
    if (res.type === 'opaqueredirect' || res.status === 401 || res.status === 403 || !res.ok) {
      return null;
    }
    const ct = (res.headers.get('content-type') || '').toLowerCase();
    if (!ct.includes('json')) {
      return null;
    }
    return await res.json();
  } catch {
    return null;
  }
}

const getCurrentYearMonth = () => {
  const now = new Date();
  return `${now.getFullYear()}-${pad2(now.getMonth() + 1)}`;
};

const getMonthBounds = (yearMonth) => {
  const [yStr, mStr] = yearMonth.split('-');
  const y = parseInt(yStr, 10);
  const m = parseInt(mStr, 10);
  const lastDay = new Date(y, m, 0).getDate();
  return {
    year: y,
    month: m,
    fromDate: `${y}-${pad2(m)}-01`,
    toDate: `${y}-${pad2(m)}-${pad2(lastDay)}`
  };
};

const parseEventDateKst = (raw) => {
  if (typeof raw !== 'string' || !raw.trim()) return null;
  const s = raw.trim();
  const isoPrefix = s.match(/^(\d{4})-(\d{2})-(\d{2})/);
  if (s.includes('T')) {
    const d = new Date(s);
    if (!isNaN(d.getTime())) {
      const kst = new Date(d.getTime() + 9 * 60 * 60 * 1000);
      return `${kst.getUTCFullYear()}-${pad2(kst.getUTCMonth() + 1)}-${pad2(kst.getUTCDate())}`;
    }
  }
  if (isoPrefix) return `${isoPrefix[1]}-${isoPrefix[2]}-${isoPrefix[3]}`;
  return null;
};

const expandDatesClamped = (startDate, endDate, fromDate, toDate) => {
  if (!startDate) return [];
  const effectiveEnd = endDate && endDate >= startDate ? endDate : startDate;
  const clampedStart = startDate < fromDate ? fromDate : startDate;
  const clampedEnd = effectiveEnd > toDate ? toDate : effectiveEnd;
  if (clampedStart > clampedEnd) return [];

  const result = [];
  const cur = new Date(`${clampedStart}T00:00:00Z`);
  const end = new Date(`${clampedEnd}T00:00:00Z`);
  let guard = 0;
  while (cur <= end && guard < 40) {
    result.push(
      `${cur.getUTCFullYear()}-${pad2(cur.getUTCMonth() + 1)}-${pad2(cur.getUTCDate())}`
    );
    cur.setUTCDate(cur.getUTCDate() + 1);
    guard++;
  }
  return result;
};

const classifyCalendarScope = (cal, userId) => {
  const type = String(cal?.type || '').toLowerCase();
  const name = String(cal?.name || '').trim();
  if (type === 'holiday' || name.includes('공휴일') || name.includes('국경일')) {
    return 'holiday';
  }
  if (
    type === 'company' ||
    cal?.newCompanyCalendar === true ||
    /(전사|회사|사내|공통|기념일|놀금|지정\s*휴일|휴일|휴무)/.test(name)
  ) {
    return 'company';
  }
  if (
    type === 'normal' ||
    cal?.defaultCalendar === true ||
    (userId != null && cal?.owner?.id === userId)
  ) {
    return 'personal';
  }
  return 'other';
};

async function fetchDaouCalendarMonth(userId, fromDate, toDate) {
  const headers = { Referer: `${DAOU_ORIGIN}/app/calendar` };
  let rawCalendars = [];

  if (userId != null) {
    const calJson = await fetchJsonWithCookies(
      `${DAOU_ORIGIN}/api/calendar/user/${userId}/calendar`,
      headers
    );
    if (Array.isArray(calJson?.data)) {
      rawCalendars = calJson.data;
    }
  }
  if (rawCalendars.length === 0) {
    const meJson = await fetchJsonWithCookies(`${DAOU_ORIGIN}/api/calendar/user/me/calendar`, headers);
    if (Array.isArray(meJson?.data)) {
      rawCalendars = meJson.data;
    }
  }

  // Also check subscribed feed ONLY for company / holiday calendars (exclude colleagues' personal calendars)
  const feedJson = await fetchJsonWithCookies(
    `${DAOU_ORIGIN}/api/calendar/feed?sort=${encodeURIComponent('sequence asc')}`,
    headers
  );
  if (Array.isArray(feedJson?.data)) {
    for (const item of feedJson.data) {
      const cal = item?.calendar;
      if (!cal || typeof cal.id !== 'number') continue;
      const scope = classifyCalendarScope(cal, userId);
      if (scope === 'company' || scope === 'holiday') {
        if (!rawCalendars.some((c) => c.id === cal.id)) {
          rawCalendars.push(cal);
        }
      }
    }
  }

  const calendars = rawCalendars
    .filter((c) => c && typeof c.id === 'number')
    .map((c) => ({
      id: c.id,
      name: String(c.name || ''),
      type: String(c.type || ''),
      scope: classifyCalendarScope(c, userId)
    }));

  const calendarById = new Map(calendars.map((c) => [String(c.id), c]));
  const targetIds = calendars
    .filter((c) => c.scope === 'holiday' || c.scope === 'company' || c.scope === 'personal')
    .map((c) => String(c.id));

  const timeMin = `${fromDate}T00:00:00.000+09:00`;
  const timeMax = `${toDate}T23:59:59.999+09:00`;
  const rawEvents = [];

  if (targetIds.length > 0) {
    const params = new URLSearchParams();
    params.set('timeMin', timeMin);
    params.set('timeMax', timeMax);
    for (const id of targetIds) params.append('calendarIds[]', id);

    const evJson = await fetchJsonWithCookies(
      `${DAOU_ORIGIN}/api/calendar/event?${params.toString()}`,
      headers
    );
    if (Array.isArray(evJson?.data)) {
      rawEvents.push(...evJson.data);
    }
  }

  // Some DaouOffice tenants return statutory holidays via type=holiday query
  const holidayParams = new URLSearchParams();
  holidayParams.set('timeMin', timeMin);
  holidayParams.set('timeMax', timeMax);
  holidayParams.set('type', 'holiday');
  const holJson = await fetchJsonWithCookies(
    `${DAOU_ORIGIN}/api/calendar/event?${holidayParams.toString()}`,
    headers
  );
  if (Array.isArray(holJson?.data)) {
    rawEvents.push(...holJson.data);
  }

  const seen = new Set();
  const normalizedEvents = [];

  for (const ev of rawEvents) {
    if (!ev || typeof ev !== 'object') continue;
    const title = String(ev.summary || ev.title || ev.subject || ev.eventName || ev.name || '').trim();
    if (!title) continue;

    const startRaw = ev.startTime || ev.startDateTime || ev.start || ev.endTime;
    const endRaw = ev.endTime || ev.endDateTime || ev.end || startRaw;
    const startDate = parseEventDateKst(startRaw);
    let endDate = parseEventDateKst(endRaw) || startDate;

    // All-day events sometimes have exclusive midnight next-day endTime (e.g. 2026-12-26T00:00:00+09:00)
    if (
      typeof endRaw === 'string' &&
      /T00:00:00/.test(endRaw) &&
      endDate &&
      startDate &&
      endDate > startDate
    ) {
      const prev = new Date(`${endDate}T00:00:00Z`);
      prev.setUTCDate(prev.getUTCDate() - 1);
      endDate = `${prev.getUTCFullYear()}-${pad2(prev.getUTCMonth() + 1)}-${pad2(prev.getUTCDate())}`;
    }

    const calMeta = calendarById.get(String(ev.calendarId ?? ''));
    const evType = String(ev.type || '').toLowerCase();
    const scope =
      evType === 'holiday' || ev.holiday === true
        ? 'holiday'
        : calMeta?.scope || (evType === 'company' ? 'company' : 'personal');
    const allDay = ev.timeType === 'allday' || ev.allDay === true || evType === 'holiday';

    const dates = expandDatesClamped(startDate, endDate, fromDate, toDate);
    for (const d of dates) {
      const key = `${d}|${title}|${scope}`;
      if (seen.has(key)) continue;
      seen.add(key);
      normalizedEvents.push({
        date: d,
        title,
        eventType: evType || (allDay ? 'allday' : 'timed'),
        calendarName: calMeta?.name || (scope === 'holiday' ? '공휴일' : ''),
        calendarScope: scope,
        allDay
      });
    }
  }

  return {
    calendarSource: calendars.length > 0 || normalizedEvents.length > 0 ? 'daou-calendar-api' : 'none',
    calendars,
    calendarEvents: normalizedEvents
  };
}

const parseDurationMinutesBg = (raw) => {
  if (typeof raw === 'number' && isFinite(raw) && raw > 0) {
    if (raw > 100000) return Math.round(raw / 60000);
    if (raw > 1440) return Math.round(raw / 60);
    return Math.round(raw);
  }
  if (typeof raw !== 'string') return 0;
  const s = raw.trim();
  if (!s) return 0;
  let m = s.match(/(\d+)\s*h\s*(\d+)\s*m/i) || s.match(/(\d+)\s*시간\s*(\d+)\s*분/);
  if (m) return parseInt(m[1], 10) * 60 + parseInt(m[2], 10);
  m = s.match(/(\d+)\s*시간(?!\s*\d)/);
  if (m) return parseInt(m[1], 10) * 60;
  m = s.match(/^(\d{1,2}):([0-5]\d)(?::([0-5]\d))?$/);
  if (m) return parseInt(m[1], 10) * 60 + parseInt(m[2], 10);
  return 0;
};

const normalizeDateBg = (raw) => {
  if (typeof raw !== 'string') return null;
  const s = raw.trim();
  let m = s.match(/(\d{4})[-./](\d{1,2})[-./](\d{1,2})/);
  if (m) return `${m[1]}-${pad2(parseInt(m[2], 10))}-${pad2(parseInt(m[3], 10))}`;
  m = s.match(/^(\d{4})(\d{2})(\d{2})$/);
  if (m) return `${m[1]}-${m[2]}-${m[3]}`;
  return null;
};

function extractAttendanceDaysFromJson(json, yearMonth) {
  const daysMap = new Map();
  let monthTotals = null;

  const upsert = (date, rec) => {
    if (!date || !date.startsWith(yearMonth)) return;
    const cur = daysMap.get(date) || {
      date,
      clockIn: null,
      clockOut: null,
      workedMinutes: 0,
      isHoliday: false,
      holidayName: null,
      leaveLabel: null,
      statusLabel: null
    };
    if (rec.clockIn && !cur.clockIn) cur.clockIn = rec.clockIn;
    if (rec.clockOut && !cur.clockOut) cur.clockOut = rec.clockOut;
    if (rec.workedMinutes > cur.workedMinutes) cur.workedMinutes = rec.workedMinutes;
    if (rec.isHoliday) cur.isHoliday = true;
    if (rec.holidayName && !cur.holidayName) cur.holidayName = rec.holidayName;
    if (rec.leaveLabel && !cur.leaveLabel) cur.leaveLabel = rec.leaveLabel;
    if (rec.statusLabel && !cur.statusLabel) cur.statusLabel = rec.statusLabel;
    daysMap.set(date, cur);
  };

  if (json?.workingTime && typeof json.workingTime === 'object') {
    monthTotals = {
      normalMinutes: parseDurationMinutesBg(json.workingTime.normalStr ?? json.workingTime.normal),
      extensionMinutes: parseDurationMinutesBg(json.workingTime.extensionStr ?? json.workingTime.extension),
      nightMinutes: parseDurationMinutesBg(json.workingTime.nightStr ?? json.workingTime.night),
      totalMinutes: parseDurationMinutesBg(json.workingTime.totalStr ?? json.workingTime.total)
    };
  }

  const visit = (obj) => {
    if (!obj || typeof obj !== 'object') return;
    if (Array.isArray(obj)) {
      obj.forEach(visit);
      return;
    }

    const rawDate =
      obj.detailDay?.day ??
      obj.accrualDate ??
      obj.workDate ??
      obj.baseDate ??
      obj.attndDate ??
      obj.targetDate ??
      obj.solarDate ??
      obj.logDate ??
      obj.date;
    const isoDate = normalizeDateBg(String(rawDate || ''));

    if (isoDate && isoDate.startsWith(yearMonth)) {
      const inRaw = isoToLocalHms(
        obj.startWorkTime ??
          obj.clockInTime ??
          obj.workInTime ??
          obj.attndInTime ??
          obj.clockInHistory?.checkTime
      );
      const outRaw = isoToLocalHms(
        obj.endWorkTime ??
          obj.clockOutTime ??
          obj.workOutTime ??
          obj.attndOutTime ??
          obj.clockOutHistory?.checkTime
      );

      let workedMinutes = 0;
      const candidates = [
        obj.dailyWorkHoursDto?.sumWorkingHours,
        obj.sumWorkingHours,
        obj.workingTime?.totalStr,
        obj.workingTime?.total,
        obj.totalWorkingHours,
        obj.recognizedWorkingHours,
        obj.workTime
      ];
      for (const c of candidates) {
        const mins = parseDurationMinutesBg(c);
        if (mins > 0) {
          workedMinutes = mins;
          break;
        }
      }

      const statusText = [
        obj.dayWorkStatusName,
        obj.workStatusName,
        obj.vacationName,
        obj.leaveName,
        obj.holidayName,
        obj.statusName
      ]
        .filter((v) => typeof v === 'string' && v.trim())
        .join(' ')
        .trim();

      const isHoliday = Boolean(
        obj.holiDay === true ||
          obj.holiday === true ||
          obj.isHoliday === true ||
          /(놀금|지정\s*휴일|공휴일|대체공휴일|임시공휴일|창립기념일|휴일|휴무)/.test(statusText)
      );
      const leaveLabel = /(반반차|오전반차|오후반차|반차|연차|월차|휴가|병가|경조)/.test(statusText)
        ? statusText
        : null;

      if (inRaw || outRaw || workedMinutes > 0 || isHoliday || leaveLabel) {
        upsert(isoDate, {
          clockIn: inRaw ? inRaw.slice(0, 5) : null,
          clockOut: outRaw ? outRaw.slice(0, 5) : null,
          workedMinutes,
          isHoliday,
          holidayName: typeof obj.holidayName === 'string' && obj.holidayName.trim() ? obj.holidayName.trim() : null,
          leaveLabel,
          statusLabel: statusText || null
        });
      }
    }

    for (const k of Object.keys(obj)) {
      if (typeof obj[k] === 'object') visit(obj[k]);
    }
  };

  try {
    visit(json);
  } catch {}

  return {
    days: Array.from(daysMap.values()).sort((a, b) => a.date.localeCompare(b.date)),
    monthTotals
  };
}

function rewriteUrlForMonth(rawUrl, yearMonth, fromDate, toDate) {
  try {
    const abs = rawUrl.startsWith('http') ? rawUrl : `${DAOU_ORIGIN}${rawUrl.startsWith('/') ? '' : '/'}${rawUrl}`;
    const u = new URL(abs);
    const compactYm = yearMonth.replace('-', '');
    let changed = false;
    for (const [k, v] of u.searchParams.entries()) {
      if (/^\d{4}-\d{2}-\d{2}$/.test(v)) {
        if (k.toLowerCase().includes('end') || k.toLowerCase().includes('to')) {
          u.searchParams.set(k, toDate);
        } else {
          u.searchParams.set(k, fromDate);
        }
        changed = true;
      } else if (/^\d{4}-\d{2}$/.test(v)) {
        u.searchParams.set(k, yearMonth);
        changed = true;
      } else if (/^\d{6}$/.test(v) && (v.startsWith('202') || v.startsWith('203'))) {
        u.searchParams.set(k, compactYm);
        changed = true;
      }
    }
    if (!changed && /\/20\d{2}-\d{2}(-\d{2})?/.test(u.pathname)) {
      u.pathname = u.pathname.replace(/\/20\d{2}-\d{2}(-\d{2})?/, `/${fromDate}`);
    }
    return u.toString();
  } catch {
    return null;
  }
}

async function fetchDaouAttendanceMonth(userId, yearMonth, fromDate, toDate) {
  const merged = new Map();
  let attendanceSource = 'none';
  let monthTotals = null;

  const mergeDays = (days, sourceLabel) => {
    if (!Array.isArray(days) || days.length === 0) return;
    if (attendanceSource === 'none') attendanceSource = sourceLabel;
    for (const d of days) {
      if (!d || !d.date || !d.date.startsWith(yearMonth)) continue;
      const cur = merged.get(d.date) || {
        date: d.date,
        clockIn: null,
        clockOut: null,
        workedMinutes: 0,
        isHoliday: false,
        holidayName: null,
        leaveLabel: null,
        statusLabel: null
      };
      if (d.clockIn && !cur.clockIn) cur.clockIn = d.clockIn;
      if (d.clockOut && !cur.clockOut) cur.clockOut = d.clockOut;
      if (typeof d.workedMinutes === 'number' && d.workedMinutes > cur.workedMinutes) {
        cur.workedMinutes = d.workedMinutes;
      }
      if (d.isHoliday) cur.isHoliday = true;
      if (d.holidayName && !cur.holidayName) cur.holidayName = d.holidayName;
      if (d.leaveLabel && !cur.leaveLabel) cur.leaveLabel = d.leaveLabel;
      if (d.statusLabel && !cur.statusLabel) cur.statusLabel = d.statusLabel;
      merged.set(d.date, cur);
    }
  };

  // 1. Try open DaouOffice tab extraction (intercepted API + DOM table)
  try {
    const tabs = await queryDaouTabs();
    const attendanceTab = pickBestAttendanceTab(tabs);
    if (attendanceTab && attendanceTab.id != null) {
      await ensureMainWorldHook(attendanceTab.id);
      const tabRes = await sendMessageToTabSafe(attendanceTab.id, {
        type: 'WORKDOT_EXTRACT_MONTHLY',
        yearMonth
      });
      if (tabRes?.discoveredMonthlyApiUrl) {
        discoveredMonthlyApiUrl = tabRes.discoveredMonthlyApiUrl;
      }
      if (Array.isArray(tabRes?.days) && tabRes.days.length > 0) {
        mergeDays(tabRes.days, 'tab-extract');
      }
    }
  } catch {}

  // 2. Try discovered monthly API URL rewritten for target month
  if (discoveredMonthlyApiUrl) {
    const rewritten = rewriteUrlForMonth(discoveredMonthlyApiUrl, yearMonth, fromDate, toDate);
    if (rewritten) {
      const dJson = await fetchJsonWithCookies(rewritten, {
        Referer: TARGET_ATTENDANCE_URL,
        timezoneoffset: '540'
      });
      if (dJson) {
        const parsed = extractAttendanceDaysFromJson(dJson, yearMonth);
        if (parsed.monthTotals) monthTotals = parsed.monthTotals;
        if (parsed.days.length > 0) {
          mergeDays(parsed.days, 'discovered-api');
        }
      }
    }
  }

  // 3. Try classic EHR Timeline Month API
  if (userId != null) {
    const timelineUrl = `${DAOU_ORIGIN}/api/ehr/timeline/month?baseDate=${encodeURIComponent(fromDate)}&userId=${encodeURIComponent(String(userId))}`;
    const tJson = await fetchJsonWithCookies(timelineUrl, {
      Referer: `${DAOU_ORIGIN}/app/ehr`,
      timezoneoffset: '540'
    });
    if (tJson) {
      const parsed = extractAttendanceDaysFromJson(tJson, yearMonth);
      if (parsed.monthTotals) monthTotals = parsed.monthTotals;
      if (parsed.days.length > 0) {
        mergeDays(parsed.days, 'ehr-timeline-api');
      }
    }
  }

  // 4. Fallback probes for newer DaouOffice Attend v2 endpoints if still sparse
  if (merged.size < 2) {
    const candidateUrls = [
      `${DAOU_ORIGIN}/api/attend/normal/my-attendance-status?type=monthly&baseDate=${encodeURIComponent(fromDate)}`,
      `${DAOU_ORIGIN}/api/attend/normal/timeline/month?baseDate=${encodeURIComponent(fromDate)}`,
      `${DAOU_ORIGIN}/api/attend/normal/status/monthly?baseDate=${encodeURIComponent(fromDate)}`,
      `${DAOU_ORIGIN}/api/attend/normal/work-status/month?baseDate=${encodeURIComponent(fromDate)}`
    ];
    for (const url of candidateUrls) {
      const json = await fetchJsonWithCookies(url, {
        Referer: TARGET_ATTENDANCE_URL,
        timezoneoffset: '540'
      });
      if (!json) continue;
      const parsed = extractAttendanceDaysFromJson(json, yearMonth);
      if (parsed.days.length > 0) {
        if (parsed.monthTotals && !monthTotals) monthTotals = parsed.monthTotals;
        mergeDays(parsed.days, 'attend-api');
        discoveredMonthlyApiUrl = url;
        break;
      }
    }
  }

  return {
    attendanceSource,
    attendanceDays: Array.from(merged.values()).sort((a, b) => a.date.localeCompare(b.date)),
    monthTotals
  };
}

function normalizeRawCalendarBundle(rawCalendars, rawEvents, userId, fromDate, toDate) {
  const calendars = (rawCalendars || [])
    .filter((c) => c && typeof c.id === 'number')
    .map((c) => ({
      id: c.id,
      name: String(c.name || ''),
      type: String(c.type || ''),
      scope: classifyCalendarScope(c, userId)
    }));

  const calendarById = new Map(calendars.map((c) => [String(c.id), c]));
  const seen = new Set();
  const normalizedEvents = [];

  for (const ev of rawEvents || []) {
    if (!ev || typeof ev !== 'object') continue;
    const title = String(ev.summary || ev.title || ev.subject || ev.eventName || ev.name || '').trim();
    if (!title) continue;

    const startRaw = ev.startTime || ev.startDateTime || ev.start || ev.endTime;
    const endRaw = ev.endTime || ev.endDateTime || ev.end || startRaw;
    const startDate = parseEventDateKst(startRaw);
    let endDate = parseEventDateKst(endRaw) || startDate;

    if (
      typeof endRaw === 'string' &&
      /T00:00:00/.test(endRaw) &&
      endDate &&
      startDate &&
      endDate > startDate
    ) {
      const prev = new Date(`${endDate}T00:00:00Z`);
      prev.setUTCDate(prev.getUTCDate() - 1);
      endDate = `${prev.getUTCFullYear()}-${pad2(prev.getUTCMonth() + 1)}-${pad2(prev.getUTCDate())}`;
    }

    const calMeta = calendarById.get(String(ev.calendarId ?? ''));
    const evType = String(ev.type || '').toLowerCase();
    const scope =
      evType === 'holiday' || ev.holiday === true
        ? 'holiday'
        : calMeta?.scope || (evType === 'company' ? 'company' : 'personal');
    const allDay = ev.timeType === 'allday' || ev.allDay === true || evType === 'holiday';

    const dates = expandDatesClamped(startDate, endDate, fromDate, toDate);
    for (const d of dates) {
      const key = `${d}|${title}|${scope}`;
      if (seen.has(key)) continue;
      seen.add(key);
      normalizedEvents.push({
        date: d,
        title,
        eventType: evType || (allDay ? 'allday' : 'timed'),
        calendarName: calMeta?.name || (scope === 'holiday' ? '공휴일' : ''),
        calendarScope: scope,
        allDay
      });
    }
  }

  return {
    calendarSource: calendars.length > 0 || normalizedEvents.length > 0 ? 'daou-calendar-api' : 'none',
    calendars,
    calendarEvents: normalizedEvents
  };
}

function parseDopCalendarMonthBg(calData, ym) {
  const list = calData?.data?.dayInfoList || calData?.dayInfoList;
  if (!Array.isArray(list) || list.length === 0) return { days: [], calendarEvents: [] };

  const days = [];
  const calendarEvents = [];

  for (const item of list) {
    if (!item || typeof item !== 'object') continue;
    const isoDate = normalizeDateBg(String(item.accrualDate || ''));
    if (!isoDate || !isoDate.startsWith(ym)) continue;

    const wi = item.workInfo || {};
    const inHms = isoToLocalHms(wi.startWorkTime);
    const outHms = isoToLocalHms(wi.endWorkTime);
    const clockIn = inHms ? inHms.slice(0, 5) : null;
    const clockOut = outHms ? outHms.slice(0, 5) : null;
    const workedSeconds = typeof wi.sumWorkingHours === 'number' && wi.sumWorkingHours > 0 ? wi.sumWorkingHours : 0;
    const unApprovedOtSec =
      typeof wi.unApprovedOvertimeWorkingHours === 'number' && wi.unApprovedOvertimeWorkingHours > 0
        ? wi.unApprovedOvertimeWorkingHours
        : 0;
    const workedMinutes = Math.round((workedSeconds / 60) * 10) / 10;
    const unApprovedOvertimeMinutes = Math.round((unApprovedOtSec / 60) * 10) / 10;

    const leaves = Array.isArray(item.leaveList) ? item.leaveList : [];
    let leaveSeconds = 0;
    const leaveTitles = [];
    for (const lv of leaves) {
      if (!lv || typeof lv !== 'object') continue;
      const sec = typeof lv.leaveHours === 'number' ? lv.leaveHours : 0;
      leaveSeconds += sec;
      const t = String(lv.title || lv.leaveName || lv.name || '휴가').trim();
      const hrs = sec > 0 ? Math.round((sec / 3600) * 10) / 10 : 0;
      const labeled = hrs > 0 && hrs < 8 ? `${t}(${hrs}h)` : t;
      if (labeled) leaveTitles.push(labeled);
      calendarEvents.push({
        date: isoDate,
        title: labeled || '휴가',
        eventType: 'leave',
        calendarName: '다우오피스 근태',
        calendarScope: 'personal',
        allDay: sec >= 28800
      });
    }
    const leaveMinutes = Math.round((leaveSeconds / 60) * 10) / 10;

    const holidays = Array.isArray(item.holidayList) ? item.holidayList : [];
    const holTitles = [];
    for (const h of holidays) {
      const hTitle =
        typeof h === 'string'
          ? h.trim()
          : String(h?.title || h?.holidayName || h?.name || h?.summary || h?.description || '').trim();
      if (hTitle) {
        holTitles.push(hTitle);
        const isComp = /(놀금|지정|창립|전사|회사|사내|패밀리|리프레시|휴무)/.test(hTitle);
        calendarEvents.push({
          date: isoDate,
          title: hTitle,
          eventType: 'holiday',
          calendarName: isComp ? '사내 지정휴일' : '다우오피스 휴일',
          calendarScope: isComp ? 'company' : 'holiday',
          allDay: true
        });
      }
    }

    const dayType = String(item.dayType || '').toUpperCase();
    const dt = new Date(`${isoDate}T00:00:00+09:00`);
    const dow = dt.getDay();
    const isWeekend = dow === 0 || dow === 6;
    const isNonWorkingDayType = dayType !== '' && dayType !== 'WORKING_DAY' && dayType !== 'WORK_DAY' && !isWeekend;

    const isHoliday = holTitles.length > 0 || isNonWorkingDayType;
    const holidayName =
      holTitles.length > 0
        ? holTitles.join(', ')
        : isNonWorkingDayType
          ? (dayType.includes('PAID') || dayType.includes('COMPANY') ? '지정휴일(놀금)' : '휴일')
          : null;

    if (isHoliday && holTitles.length === 0 && holidayName) {
      calendarEvents.push({
        date: isoDate,
        title: holidayName,
        eventType: 'holiday',
        calendarName: '다우오피스 근태 캘린더',
        calendarScope: holidayName.includes('지정') || holidayName.includes('놀금') ? 'company' : 'holiday',
        allDay: true
      });
    }

    days.push({
      date: isoDate,
      clockIn,
      clockOut,
      workedMinutes,
      unApprovedOvertimeMinutes,
      leaveMinutes,
      isHoliday,
      holidayName,
      leaveLabel: leaveTitles.length > 0 ? leaveTitles.join(', ') : null,
      statusLabel: dayType || null,
      dayType
    });
  }

  return { days, calendarEvents };
}

async function fetchDopMonthlyViaCookies(ym, fromDate, toDate) {
  const calUrl = `${DAOU_ORIGIN}/api/attend/normal/work/calendar/monthly?accrualDate=${encodeURIComponent(fromDate)}`;
  const recUrl = `${DAOU_ORIGIN}/api/attend/normal/work/user/record/monthly?accrualDate=${encodeURIComponent(fromDate)}`;

  const fetchWithStatus = async (url) => {
    try {
      const res = await fetch(url, {
        method: 'GET',
        credentials: 'include',
        redirect: 'manual',
        headers: { Accept: 'application/json', 'X-Requested-With': 'XMLHttpRequest', timezoneoffset: '540' }
      });
      if (res.type === 'opaqueredirect' || res.status === 401 || res.status === 403) {
        return { status: res.status || 401, data: null };
      }
      if (!res.ok) return { status: res.status, data: null };
      const ct = (res.headers.get('content-type') || '').toLowerCase();
      if (!ct.includes('json')) return { status: res.status, data: null };
      return { status: res.status, data: await res.json() };
    } catch {
      return { status: 0, data: null };
    }
  };

  let [calRes, recRes] = await Promise.all([fetchWithStatus(calUrl), fetchWithStatus(recUrl)]);
  const authExpired = calRes.status === 401 || calRes.status === 403 || recRes.status === 401;

  let parsed = calRes.data ? parseDopCalendarMonthBg(calRes.data, ym) : { days: [], calendarEvents: [] };
  if (!authExpired && parsed.days.length === 0 && toDate && toDate !== fromDate) {
    const [calEnd, recEnd] = await Promise.all([
      fetchWithStatus(`${DAOU_ORIGIN}/api/attend/normal/work/calendar/monthly?accrualDate=${encodeURIComponent(toDate)}`),
      fetchWithStatus(`${DAOU_ORIGIN}/api/attend/normal/work/user/record/monthly?accrualDate=${encodeURIComponent(toDate)}`)
    ]);
    if (calEnd.data) parsed = parseDopCalendarMonthBg(calEnd.data, ym);
    if (recEnd.data && !recRes.data) recRes = recEnd;
  }

  let dopRecordSummary = null;
  if (recRes.data?.data) {
    const rd = recRes.data.data;
    const uwh = rd.userWorkingHours || {};
    dopRecordSummary = {
      workGroupName: rd.workGroupInfo?.workGroupName || null,
      workRuleType: rd.workGroupInfo?.workRuleType || null,
      totalWorkingDays: typeof rd.totalWorkingDays === 'number' ? rd.totalWorkingDays : null,
      minRequiredWorkingMinutes:
        typeof rd.minRequiredWorkingHours === 'number'
          ? Math.round((rd.minRequiredWorkingHours / 60) * 10) / 10
          : null,
      maxRequiredWorkingMinutes:
        typeof rd.maxRequiredWorkingHours === 'number'
          ? Math.round((rd.maxRequiredWorkingHours / 60) * 10) / 10
          : null,
      cumulativeWorkingMinutes:
        typeof uwh.cumulativeWorkingHours === 'number'
          ? Math.round((uwh.cumulativeWorkingHours / 60) * 10) / 10
          : null,
      sumWorkingMinutes:
        typeof uwh.sumWorkingHours === 'number'
          ? Math.round((uwh.sumWorkingHours / 60) * 10) / 10
          : null,
      leaveMinutes:
        typeof uwh.leaveHours === 'number' ? Math.round((uwh.leaveHours / 60) * 10) / 10 : null,
      unApprovedOvertimeMinutes:
        typeof uwh.unApprovedOverTimeWorkingHours === 'number'
          ? Math.round((uwh.unApprovedOverTimeWorkingHours / 60) * 10) / 10
          : null,
      overtimeRecognizeType: rd.workGroupInfo?.overtimeWorkRecognizeType || null,
      remainWorkingDays: typeof uwh.remainWorkingDays === 'number' ? uwh.remainWorkingDays : null
    };
  }
  return { ...parsed, dopRecordSummary, authExpired };
}

async function refreshEhrSessionSilently() {
  // 1. Lightweight SSO cookie refresh via redirect-following fetch on /ehr/
  try {
    const r = await fetch(TARGET_ATTENDANCE_URL, {
      method: 'GET',
      credentials: 'include',
      redirect: 'follow'
    });
    if (r.ok && r.url && !isLoginUrl(r.url)) {
      const check = await fetch(GADGET_TODAY_API, {
        method: 'GET',
        credentials: 'include',
        redirect: 'manual',
        headers: { Accept: 'application/json' }
      });
      if (check.ok) return { ok: true, needsLogin: false };
    }
  } catch {}

  // 2. If SSO requires JS redirect to issue EHR cookie, open a quiet inactive tab briefly and close it
  let tempTab = null;
  try {
    tempTab = await chrome.tabs.create({ url: TARGET_ATTENDANCE_URL, active: false });
    if (tempTab?.id == null) return { ok: false, needsLogin: false };

    const loaded = await waitForTabComplete(tempTab.id, 10000);
    const url = getTabUrl(loaded || tempTab);
    if (isLoginUrl(url)) {
      const readyTab = await tryAutoLoginAndReachAttendanceTab(loaded || tempTab);
      if (readyTab) {
        await sleep(800);
        return { ok: true, needsLogin: false, tempTabId: tempTab.id };
      }
      return { ok: false, needsLogin: true, tempTabId: tempTab.id, keepTabOpen: true };
    }

    await sleep(1200);
    return { ok: true, needsLogin: false, tempTabId: tempTab.id };
  } catch {
    return { ok: false, needsLogin: false };
  } finally {
    // Cleanup happens in caller after retry if tempTabId was kept; remove if failed without login
  }
}

async function syncDashboardMonth(requestedYearMonth, isUserAction = false) {
  if (isDashboardSyncing) return null;
  isDashboardSyncing = true;
  lastDashboardSyncTs = Date.now();

  let tempTabToClose = null;

  try {
    const ym =
      requestedYearMonth && /^\d{4}-\d{2}$/.test(requestedYearMonth)
        ? requestedYearMonth
        : getCurrentYearMonth();
    const { fromDate, toDate } = getMonthBounds(ym);

    const runFetchAttempt = async () => {
      let pageRes = null;
      try {
        const tabs = await queryDaouTabs();
        const targetTab = pickBestAttendanceTab(tabs) || tabs.find((t) => !isLoginUrl(getTabUrl(t)));
        if (targetTab && targetTab.id != null) {
          await ensureMainWorldHook(targetTab.id);
          pageRes = await sendMessageToTabSafe(targetTab.id, {
            type: 'WORKDOT_EXTRACT_MONTHLY',
            yearMonth: ym
          });
        }
      } catch {}

      let attendanceDays = Array.isArray(pageRes?.days) ? pageRes.days : [];
      let calendarEvents = Array.isArray(pageRes?.dopCalendarEvents) ? pageRes.dopCalendarEvents : [];
      let dopRecordSummary = pageRes?.dopRecordSummary || null;
      let attendanceSource = pageRes?.attendanceSource || 'none';
      let calendarSource = pageRes?.calendarSource || 'none';
      let authExpired = Boolean(pageRes?.authExpired);

      if (attendanceDays.length === 0) {
        const dopDirect = await fetchDopMonthlyViaCookies(ym, fromDate, toDate);
        if (dopDirect.authExpired) authExpired = true;
        if (dopDirect.days.length > 0) {
          attendanceDays = dopDirect.days;
          calendarEvents = dopDirect.calendarEvents;
          dopRecordSummary = dopDirect.dopRecordSummary || dopRecordSummary;
          attendanceSource = 'dop-work-calendar-api';
          calendarSource = 'dop-work-calendar-api';
          authExpired = false;
        }
      }

      return { pageRes, attendanceDays, calendarEvents, dopRecordSummary, attendanceSource, calendarSource, authExpired };
    };

    let attempt = await runFetchAttempt();

    // If EHR returned 401 (e.g., user is on /gw/app/board and EHR cookie expired), silently refresh EHR SSO session and retry!
    if (attempt.authExpired && attempt.attendanceDays.length === 0) {
      const refreshRes = await refreshEhrSessionSilently();
      if (refreshRes.tempTabId != null && !refreshRes.keepTabOpen) {
        tempTabToClose = refreshRes.tempTabId;
      }
      if (refreshRes.ok) {
        attempt = await runFetchAttempt();
      } else if (refreshRes.needsLogin) {
        if (isUserAction && refreshRes.tempTabId != null) {
          try {
            const t = await chrome.tabs.get(refreshRes.tempTabId);
            await focusTab(t);
          } catch {}
        }
        return { needsLogin: true, yearMonth: ym };
      }
    }

    let { pageRes, attendanceDays, calendarEvents, dopRecordSummary, attendanceSource, calendarSource } = attempt;
    let calendars = [];
    let userId = pageRes?.userId ?? null;
    let userName = pageRes?.userName ?? null;

    // Classic DaouOffice fallback (only if DOP API wasn't available and not 401)
    if (attendanceDays.length === 0 && !attempt.authExpired) {
      if (userId == null) {
        const sessionJson = await fetchJsonWithCookies(`${DAOU_ORIGIN}/api/user/session`);
        userId = sessionJson?.data?.id ?? null;
        userName = sessionJson?.data?.name ?? userName;
      }

      if (pageRes && ((pageRes.rawCalendars?.length || 0) > 0 || (pageRes.rawEvents?.length || 0) > 0)) {
        const calBundle = normalizeRawCalendarBundle(pageRes.rawCalendars, pageRes.rawEvents, userId, fromDate, toDate);
        calendars = calBundle.calendars;
        calendarEvents = calBundle.calendarEvents;
        calendarSource = calBundle.calendarSource;
      } else if (userId != null) {
        const calBundle = await fetchDaouCalendarMonth(userId, fromDate, toDate).catch(() => ({
          calendarSource: 'none',
          calendars: [],
          calendarEvents: []
        }));
        calendars = calBundle.calendars;
        calendarEvents = calBundle.calendarEvents;
        calendarSource = calBundle.calendarSource;
      }

      const attRes = await fetchDaouAttendanceMonth(userId, ym, fromDate, toDate).catch(() => ({
        attendanceSource: 'none',
        attendanceDays: [],
        monthTotals: null
      }));
      attendanceDays = attRes.attendanceDays;
      attendanceSource = attRes.attendanceSource;
    }

    const payload = {
      yearMonth: ym,
      fetchedAt: new Date().toISOString(),
      userId,
      userName: userName || dopRecordSummary?.workGroupName || null,
      attendanceSource,
      calendarSource,
      calendars,
      calendarEvents,
      attendanceDays,
      dopRecordSummary,
      debug: pageRes?.debug || null
    };

    await postDashboardData(payload);
    return { needsLogin: Boolean(attempt.authExpired && attendanceDays.length === 0), payload };
  } finally {
    if (tempTabToClose != null) {
      try {
        chrome.tabs.remove(tempTabToClose).catch(() => {});
      } catch {}
    }
    isDashboardSyncing = false;
  }
}

const isoToLocalHms = (raw) => {
  if (typeof raw !== 'string' || !raw) return null;
  if (raw.includes('T')) {
    const d = new Date(raw);
    if (!isNaN(d.getTime())) {
      return `${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;
    }
  }
  const m = raw.match(/\b([01]\d|2[0-3]):[0-5]\d(:[0-5]\d)?\b/);
  return m ? m[0] : null;
};

async function fetchAttendanceFromCookies() {
  try {
    const res = await fetch(GADGET_TODAY_API, {
      method: 'GET',
      credentials: 'include',
      redirect: 'manual',
      headers: {
        Accept: 'application/json',
        'X-Requested-With': 'XMLHttpRequest'
      }
    });

    if (res.type === 'opaqueredirect' || res.status === 401 || res.status === 403 || !res.ok) {
      return null;
    }

    const ct = (res.headers.get('content-type') || '').toLowerCase();
    if (!ct.includes('json')) {
      return null;
    }

    const json = await res.json();
    const gd = json?.data;
    if (!gd) {
      return null;
    }

    const clockIn = isoToLocalHms(gd.startWorkTime);
    const clockOut = isoToLocalHms(gd.endWorkTime);
    const ws = String(gd.workStatusName || '').trim();
    const dwt = String(gd.displayWorkType || '').trim().toUpperCase();

    let state = 'OFF_WORK';
    let badgeText = '퇴근';

    if (ws.includes('휴게') || ws.includes('외출')) {
      state = 'BREAK';
      badgeText = '휴게';
    } else if (ws === '출근' || ws === '업무' || ws.includes('근무') || dwt === 'ON') {
      state = 'WORKING';
      badgeText = '근무중';
    } else if (ws === '퇴근' || ws === '업무종료' || dwt === 'OFF' || clockOut) {
      state = 'OFF_WORK';
      badgeText = '퇴근';
    } else if (clockIn && !clockOut) {
      state = 'WORKING';
      badgeText = '근무중';
    } else {
      state = 'OFF_WORK';
      badgeText = '출근 전';
    }

    const canClockIn = Boolean(gd.clockInWorkStatusId);
    const ableList = Array.isArray(gd.ableWorkStatusList) ? gd.ableWorkStatusList : [];
    const canResumeWork = !canClockIn && ableList.some((it) => (it.workStatusName || '').includes('업무'));

    return {
      isLoginPage: false,
      url: TARGET_ATTENDANCE_URL,
      state,
      clockIn,
      clockOut,
      clockOutExplicitlyUnset: Boolean(clockIn && !clockOut),
      duration: null,
      breakRanges: [],
      userBreakRanges: [],
      activeBreakStart: null,
      badgeText,
      apiStatus: ws || dwt,
      canClockIn,
      canResumeWork
    };
  } catch {
    return null;
  }
}

const getTabUrl = (tab) => tab?.url || tab?.pendingUrl || '';

async function queryDaouTabs() {
  try {
    const allTabs = await chrome.tabs.query({});
    return allTabs.filter((t) => getTabUrl(t).startsWith(DAOU_ORIGIN));
  } catch {
    try {
      return await chrome.tabs.query({ url: `${DAOU_ORIGIN}/*` });
    } catch {
      return [];
    }
  }
}

function pickBestAttendanceTab(tabs) {
  if (!tabs || tabs.length === 0) return null;
  return (
    tabs.find((t) => (t.url || '').includes('/ehr/app/attend') && !isLoginUrl(t.url)) ||
    tabs.find((t) => (t.url || '').includes('/ehr/') && !isLoginUrl(t.url)) ||
    tabs.find((t) => (t.url || '').includes('/home') && !isLoginUrl(t.url)) ||
    null
  );
}

async function sendMessageToTabSafe(tabId, msg) {
  try {
    return await chrome.tabs.sendMessage(tabId, msg);
  } catch {
    try {
      await chrome.scripting.executeScript({ target: { tabId }, files: ['content.js'] });
      await sleep(200);
      return await chrome.tabs.sendMessage(tabId, msg);
    } catch {
      return null;
    }
  }
}

async function syncAttendance(forceFetch = false) {
  if (isSyncing) return null;
  isSyncing = true;
  lastSyncTs = Date.now();

  try {
    const tabs = await queryDaouTabs();
    const attendanceTab = pickBestAttendanceTab(tabs);

    if (attendanceTab && attendanceTab.id != null) {
      if (attendanceTab.autoDiscardable !== false) {
        chrome.tabs.update(attendanceTab.id, { autoDiscardable: false }).catch(() => {});
      }
      await ensureMainWorldHook(attendanceTab.id);
      const probe = await sendMessageToTabSafe(attendanceTab.id, {
        type: 'WORKDOT_RUN_PROBE',
        forceFetch
      });

      if (
        probe &&
        !probe.isLoginPage &&
        probe.state !== 'PAGE_OUTDATED_NEEDS_RELOAD' &&
        probe.state !== 'LOADING' &&
        probe.state !== 'UNKNOWN'
      ) {
        hasSyncedValidStatus = true;
        await postProbe(probe);
        return probe;
      }
    }

    const cookieProbe = await fetchAttendanceFromCookies();
    if (cookieProbe && !cookieProbe.isLoginPage) {
      hasSyncedValidStatus = true;
      await postProbe(cookieProbe);
      return cookieProbe;
    }

    if (!hasSyncedValidStatus) {
      const loginTab = tabs.find((t) => isLoginUrl(t.url));
      if (loginTab) {
        const loginProbe = { isLoginPage: true, url: loginTab.url || TARGET_ATTENDANCE_URL };
        await postProbe(loginProbe);
        return loginProbe;
      }
    }

    return null;
  } finally {
    isSyncing = false;
  }
}

async function waitForTabComplete(tabId, timeoutMs = 15000) {
  const start = Date.now();
  while (Date.now() - start < timeoutMs) {
    try {
      const t = await chrome.tabs.get(tabId);
      if (t.status === 'complete') return t;
    } catch {
      return null;
    }
    await sleep(300);
  }
  try {
    return await chrome.tabs.get(tabId);
  } catch {
    return null;
  }
}

async function focusTab(tab) {
  if (!tab || tab.id == null) return;
  try {
    if (tab.windowId != null) {
      await chrome.windows.update(tab.windowId, { focused: true });
    }
    await chrome.tabs.update(tab.id, { active: true });
  } catch {}
}

let isOpeningPortalTab = false;
let lastOpenPortalTs = 0;

async function openOrFocusDaouTab() {
  const now = Date.now();
  if (isOpeningPortalTab || now - lastOpenPortalTs < 1200) {
    return;
  }
  isOpeningPortalTab = true;
  lastOpenPortalTs = now;

  try {
    const tabs = await queryDaouTabs();
    const targetTab =
      tabs.find((t) => getTabUrl(t).includes('/ehr/app/attend')) ||
      tabs.find((t) => getTabUrl(t).includes('/ehr/')) ||
      tabs.find((t) => getTabUrl(t).includes('/home')) ||
      tabs.find((t) => isLoginUrl(getTabUrl(t))) ||
      tabs[0];

    if (targetTab && targetTab.id != null) {
      await focusTab(targetTab);
      if (isLoginUrl(getTabUrl(targetTab))) {
        await sendMessageToTabSafe(targetTab.id, { type: 'WORKDOT_TRY_AUTO_LOGIN', force: true });
      }
    } else {
      const created = await chrome.tabs.create({ url: TARGET_ATTENDANCE_URL, active: true });
      if (created?.windowId != null) {
        try {
          await chrome.windows.update(created.windowId, { focused: true });
        } catch {}
      }
      if (created?.id != null) {
        // 새 탭이 로그인 페이지로 리다이렉트될 경우 즉시 자동 로그인(force: true) 트리거
        (async () => {
          const loaded = await waitForTabComplete(created.id, 12000);
          if (loaded && isLoginUrl(getTabUrl(loaded))) {
            await sleep(250);
            await sendMessageToTabSafe(created.id, { type: 'WORKDOT_TRY_AUTO_LOGIN', force: true });
          }
        })().catch(() => {});
      }
    }
  } finally {
    isOpeningPortalTab = false;
  }
}

async function handleOpenPortal(cmd) {
  await openOrFocusDaouTab();

  await postCommandResult({
    id: cmd.id,
    success: true,
    needsLogin: false,
    message: '브라우저에서 다우오피스를 열었습니다.'
  });
}

const AUTO_LOGIN_STORAGE_KEY = 'workdotAutoLogin';

async function isAutoLoginReady() {
  try {
    if (!chrome.storage?.local) return false;
    const res = await new Promise((resolve) => {
      chrome.storage.local.get([AUTO_LOGIN_STORAGE_KEY], (r) => resolve(r || {}));
    });
    const cfg = res?.[AUTO_LOGIN_STORAGE_KEY];
    return Boolean(cfg && cfg.enabled && cfg.autoSubmit !== false && cfg.username && cfg.password);
  } catch {
    return false;
  }
}

async function tryAutoLoginAndReachAttendanceTab(tab) {
  if (!tab || tab.id == null) return null;
  if (!(await isAutoLoginReady())) return null;

  const tabId = tab.id;
  await sendMessageToTabSafe(tabId, { type: 'WORKDOT_TRY_AUTO_LOGIN', force: true });

  const loginDeadline = Date.now() + 12000;
  let currentTab = tab;
  let loggedIn = false;

  while (Date.now() < loginDeadline) {
    await sleep(400);
    try {
      currentTab = await chrome.tabs.get(tabId);
    } catch {
      return null;
    }
    const url = getTabUrl(currentTab);
    if (url && url.startsWith(DAOU_ORIGIN) && !isLoginUrl(url)) {
      loggedIn = true;
      break;
    }
  }

  if (!loggedIn) return null;

  currentTab = (await waitForTabComplete(tabId, 8000)) || currentTab;
  const afterUrl = getTabUrl(currentTab);
  if (isLoginUrl(afterUrl)) return null;

  if (!afterUrl.includes('/ehr/app/attend')) {
    try {
      await chrome.tabs.update(tabId, { url: TARGET_ATTENDANCE_URL });
      currentTab = (await waitForTabComplete(tabId, 10000)) || currentTab;
    } catch {
      return null;
    }
  }

  const uiDeadline = Date.now() + 4500;
  while (Date.now() < uiDeadline) {
    await sleep(450);
    const probe = await sendMessageToTabSafe(tabId, { type: 'WORKDOT_RUN_PROBE' });
    if (probe && !probe.isLoginPage && probe.state !== 'LOADING' && probe.state !== 'UNKNOWN') {
      break;
    }
  }

  return currentTab;
}

async function handleClockAction(cmd) {
  const tabs = await queryDaouTabs();
  let tab = pickBestAttendanceTab(tabs);
  let createdTempTab = false;

  if (tab && tab.id != null) {
    const probeCheck = await sendMessageToTabSafe(tab.id, { type: 'WORKDOT_RUN_PROBE' });
    if (probeCheck?.state === 'PAGE_OUTDATED_NEEDS_RELOAD') {
      await chrome.tabs.reload(tab.id);
      tab = await waitForTabComplete(tab.id, 12000);
      await sleep(1200);
    }
  }

  if (!tab || tab.id == null) {
    const loginTab = tabs.find((t) => isLoginUrl(getTabUrl(t)));
    if (loginTab) {
      const readyTab = await tryAutoLoginAndReachAttendanceTab(loginTab);
      if (readyTab && readyTab.id != null) {
        tab = readyTab;
      } else {
        await focusTab(loginTab);
        if (loginTab.id != null) {
          await sendMessageToTabSafe(loginTab.id, { type: 'WORKDOT_TRY_AUTO_LOGIN', force: true });
        }
        const loginProbe = { isLoginPage: true, url: getTabUrl(loginTab) };
        await postProbe(loginProbe);
        await postCommandResult({
          id: cmd.id,
          success: false,
          needsLogin: true,
          message: '크롬에서 다우오피스 로그인이 필요합니다.',
          probe: loginProbe
        });
        return;
      }
    } else {
      createdTempTab = true;
      tab = await chrome.tabs.create({ url: TARGET_ATTENDANCE_URL, active: false });
      if (tab?.id != null) {
        tab = await waitForTabComplete(tab.id, 15000);
        await sleep(1500);
      }
    }
  }

  if (!tab || tab.id == null) {
    await postCommandResult({
      id: cmd.id,
      success: false,
      needsLogin: false,
      message: '크롬에서 다우오피스 탭을 열지 못했습니다.'
    });
    return;
  }

  if (isLoginUrl(getTabUrl(tab))) {
    const readyTab = await tryAutoLoginAndReachAttendanceTab(tab);
    if (readyTab && readyTab.id != null) {
      tab = readyTab;
    } else {
      await focusTab(tab);
      const loginProbe = { isLoginPage: true, url: getTabUrl(tab) };
      await postProbe(loginProbe);
      await postCommandResult({
        id: cmd.id,
        success: false,
        needsLogin: true,
        message: '크롬에서 다우오피스 로그인이 필요합니다.',
        probe: loginProbe
      });
      return;
    }
  }

  await ensureMainWorldHook(tab.id);
  const execRes = await sendMessageToTabSafe(tab.id, {
    type: 'WORKDOT_EXEC_ACTION',
    action: cmd.action
  });

  if (!execRes) {
    await postCommandResult({
      id: cmd.id,
      success: false,
      needsLogin: false,
      message: '다우오피스 페이지 스크립트와 통신하지 못했습니다.'
    });
    return;
  }

  if (execRes.needsLogin) {
    await focusTab(tab);
  }

  if (execRes.probe) {
    await postProbe(execRes.probe);
  }

  await postCommandResult({
    id: cmd.id,
    success: Boolean(execRes.success),
    needsLogin: Boolean(execRes.needsLogin),
    message: execRes.message || '',
    probe: execRes.probe || null
  });

  if (createdTempTab && execRes.success && !execRes.needsLogin) {
    setTimeout(() => {
      try {
        chrome.tabs.remove(tab.id).catch(() => {});
      } catch {}
    }, 800);
  }
}

async function handleCommand(cmd) {
  if (!cmd || !cmd.action || cmd.action === 'NONE') return;

  try {
    if (cmd.action === 'OPEN_PORTAL') {
      await handleOpenPortal(cmd);
    } else if (cmd.action === 'REFRESH') {
      const probe = await syncAttendance(true);
      await postCommandResult({
        id: cmd.id,
        success: true,
        needsLogin: Boolean(probe?.isLoginPage),
        message: '새로고침 완료',
        probe
      });
    } else if (cmd.action === 'FETCH_DASHBOARD' || cmd.action.startsWith('FETCH_DASHBOARD:')) {
      const ym = cmd.action.includes(':') ? cmd.action.split(':')[1] : getCurrentYearMonth();
      const res = await syncDashboardMonth(ym, true);
      await postCommandResult({
        id: cmd.id,
        success: Boolean(res && !res.needsLogin),
        needsLogin: Boolean(res?.needsLogin),
        message: res?.needsLogin
          ? '크롬에서 다우오피스 로그인이 필요합니다.'
          : '대시보드 데이터 동기화 완료'
      });
    } else {
      await handleClockAction(cmd);
    }
  } catch (err) {
    await postCommandResult({
      id: cmd.id,
      success: false,
      needsLogin: false,
      message: err?.message || '명령 처리 중 오류'
    });
  }
}

async function pollCommandOnce() {
  if (isPolling) return;
  isPolling = true;

  try {
    const res = await bridgeFetch('/api/command', { method: 'GET' });
    if (res.ok) {
      const wasDisconnected = wasBridgeDisconnected;
      wasBridgeDisconnected = false;

      if (wasDisconnected) {
        syncAttendance(false).catch(() => {});
        setTimeout(() => syncDashboardMonth(getCurrentYearMonth()).catch(() => {}), 1500);
      }

      const cmd = await res.json();
      if (cmd && typeof cmd.version === 'string' && cmd.version) {
        lastBridgeAppVersion = cmd.version;
      }
      if (cmd && cmd.action && cmd.action !== 'NONE') {
        await handleCommand(cmd);
      } else if (lastBridgeAppVersion) {
        const currentVersion = chrome.runtime.getManifest()?.version;
        if (currentVersion && lastBridgeAppVersion !== currentVersion && !isReloading) {
          isReloading = true;
          chrome.runtime.reload();
          return;
        }
      }
    }
  } catch {
    wasBridgeDisconnected = true;
  } finally {
    isPolling = false;
  }

  const now = Date.now();
  if (!wasBridgeDisconnected && now - lastSyncTs >= SYNC_INTERVAL_MS) {
    syncAttendance(false).catch(() => {});
  }
  if (!wasBridgeDisconnected && now - lastDashboardSyncTs >= DASHBOARD_SYNC_INTERVAL_MS) {
    syncDashboardMonth(getCurrentYearMonth()).catch(() => {});
  }

  if (now - lastKeepaliveTs >= KEEPALIVE_INTERVAL_MS) {
    lastKeepaliveTs = now;
    try {
      chrome.runtime.getPlatformInfo(() => {});
    } catch {}
  }
}

function ensurePollingLoop() {
  if (pollTimer) return;
  pollCommandOnce();
  pollTimer = setInterval(pollCommandOnce, POLL_COMMAND_MS);
}

function setupAlarms() {
  try {
    chrome.alarms.create('workdot-poll', { periodInMinutes: 0.5 });
  } catch {}
}

chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm?.name === 'workdot-poll') {
    ensurePollingLoop();
    pollCommandOnce();
  }
});

chrome.tabs.onUpdated.addListener((tabId, changeInfo, tab) => {
  if (tab?.url && tab.url.startsWith(DAOU_ORIGIN)) {
    if (changeInfo.status === 'loading' || changeInfo.status === 'complete') {
      ensureMainWorldHook(tabId);
    }
    if (changeInfo.status === 'complete' && isAttendanceCapableUrl(tab.url)) {
      setTimeout(() => syncAttendance(false), 600);
    }
    if (changeInfo.status === 'complete' && isLoginUrl(tab.url)) {
      setTimeout(() => {
        sendMessageToTabSafe(tabId, { type: 'WORKDOT_TRY_AUTO_LOGIN', force: false }).catch(() => {});
      }, 300);
    }
  }
});

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg?.type === 'WORKDOT_PROBE' && msg.payload) {
    ensurePollingLoop();
    postProbe(msg.payload).then(() => sendResponse({ ok: true }));
    return true;
  }
  if (msg?.type === 'WORKDOT_GET_STATUS') {
    sendResponse({
      connected: !wasBridgeDisconnected,
      appVersion: lastBridgeAppVersion
    });
    return false;
  }
  if (msg?.type === 'WORKDOT_OPEN_DAOU') {
    openOrFocusDaouTab().then(() => sendResponse({ ok: true }));
    return true;
  }
  if (msg?.type === 'WORKDOT_TRIGGER_AUTOLOGIN_ON_ACTIVE') {
    (async () => {
      const tabs = await queryDaouTabs();
      const loginTab = tabs.find((t) => isLoginUrl(t.url));
      if (loginTab && loginTab.id != null) {
        await sendMessageToTabSafe(loginTab.id, { type: 'WORKDOT_TRY_AUTO_LOGIN', force: true });
      }
      sendResponse({ ok: true });
    })();
    return true;
  }
  return false;
});

chrome.runtime.onInstalled.addListener(() => {
  setupAlarms();
  ensurePollingLoop();
  syncAttendance(false);
});

chrome.runtime.onStartup.addListener(() => {
  setupAlarms();
  ensurePollingLoop();
  syncAttendance(false);
});

setupAlarms();
ensurePollingLoop();

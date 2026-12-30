(() => {
  if (window.__workdotContentInitialized) return;
  window.__workdotContentInitialized = true;

  const apiLogs = [];
  let probeTimer = null;
  let lastGadgetFetchTs = 0;

  const pad2 = (n) => String(n).padStart(2, '0');
  const clean = (s) => (s || '').replace(/\s+/g, ' ').trim();

  const recordApiData = (url, data) => {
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
        apiLogs.push({ url: String(url), data, ts: Date.now() });
        if (apiLogs.length > 60) apiLogs.shift();
        scheduleProbe(250);
      }
    } catch {}
  };

  window.addEventListener('message', (event) => {
    if (event.source !== window) return;
    const msg = event.data;
    if (msg && msg.__workdotMsg === 'API_DATA') {
      recordApiData(msg.url, msg.data);
    }
  });

  const ensureTodayGadgetApiData = async (force = false) => {
    const nowTs = Date.now();
    const hasRecent = apiLogs.some(
      (l) => (l.url || '').includes('gadget/today') && nowTs - l.ts < 15000
    );
    if (!force && (hasRecent || nowTs - lastGadgetFetchTs < 4000)) {
      return;
    }

    lastGadgetFetchTs = nowTs;
    try {
      const res = await fetch('/api/attend/normal/gadget/today', {
        method: 'GET',
        credentials: 'include',
        redirect: 'manual',
        headers: { Accept: 'application/json' }
      });
      if (res.type === 'opaqueredirect' || res.status === 401 || res.status === 403 || !res.ok) {
        return;
      }
      const ct = (res.headers.get('content-type') || '').toLowerCase();
      if (!ct.includes('json')) return;
      const json = await res.json();
      if (json && json.data) {
        apiLogs.push({ url: '/api/attend/normal/gadget/today', data: json, ts: Date.now() });
        if (apiLogs.length > 30) apiLogs.shift();
      }
    } catch {}
  };

  const toLocalTimeHms = (raw) => {
    if (typeof raw !== 'string') return raw;
    if (raw.includes('T')) {
      try {
        const d = new Date(raw);
        if (!isNaN(d.getTime())) {
          return `${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`;
        }
      } catch {}
    }
    return raw;
  };

  const runProbe = () => {
    const url = location.href;
    const urlLower = url.toLowerCase();

    const hasEhrAttendUi = Boolean(
      document.querySelector('.lnb_gadget.gadget_attend, .attend_card, #timelineClock, .wrap_today_time')
    );

    const isAuthUrl =
      urlLower.includes('/login') ||
      urlLower.includes('/auth') ||
      urlLower.includes('/otp') ||
      urlLower.includes('/twofactor') ||
      urlLower.includes('2fa') ||
      urlLower.includes('mfa') ||
      urlLower.includes('sso') ||
      urlLower.includes('alliance-v2');

    if (!hasEhrAttendUi) {
      if (isAuthUrl) {
        return { isLoginPage: true, url };
      }
      return { isLoginPage: false, state: 'LOADING', url };
    }

    const timeOnlyRe = /\b([01]\d|2[0-3]):[0-5]\d(:[0-5]\d)?\b/;
    const unsetRe = /(미등록|미체크|퇴근전|출근전|--:--|^-$|^-\s*:\s*-)/;

    const docs = [document];
    document.querySelectorAll('iframe').forEach((ifr) => {
      try {
        if (ifr.contentDocument) docs.push(ifr.contentDocument);
      } catch {}
    });

    const liveClockTimes = new Set();
    const now = new Date();
    for (let diff = -2; diff <= 2; diff++) {
      const d = new Date(now.getTime() + diff * 1000);
      liveClockTimes.add(`${pad2(d.getHours())}:${pad2(d.getMinutes())}:${pad2(d.getSeconds())}`);
    }
    for (const doc of docs) {
      doc.querySelectorAll('#timelineClock, .time_info, .clock, #clock, .now_time, .real_time').forEach((el) => {
        const m = clean(el.innerText).match(timeOnlyRe);
        if (m) liveClockTimes.add(m[0]);
      });
    }

    const isLiveClockValue = (t) => t && liveClockTimes.has(t);

    let clockIn = null;
    let clockOut = null;
    let clockOutExplicitlyUnset = false;
    let duration = null;
    let badgeText = null;
    let apiStatus = null;
    const breakRangesSet = new Set();

    const addBreakRange = (startStr, endStr) => {
      if (!startStr || !endStr) return;
      const sm = String(startStr).match(/([01]\d|2[0-3]):[0-5]\d/);
      const em = String(endStr).match(/([01]\d|2[0-3]):[0-5]\d/);
      if (sm && em) {
        breakRangesSet.add(`${sm[0]}~${em[0]}`);
      }
    };

    const yyyy = now.getFullYear();
    const mm = pad2(now.getMonth() + 1);
    const dd = pad2(now.getDate());
    const todayIso = `${yyyy}-${mm}-${dd}`;
    const todayDot = `${yyyy}.${mm}.${dd}`;
    const todayCompact = `${yyyy}${mm}${dd}`;

    // 전략 0: 다우오피스 EHR 좌측 실시간 근태 가젯 DOM
    for (const doc of docs) {
      const gadget = doc.querySelector('.lnb_gadget.gadget_attend, .attend_card');
      if (!gadget) continue;

      const timeEl = gadget.querySelector('.wrap_today_time .today_time, .today_time');
      const dateTxt = clean(timeEl?.innerText || '');
      if (dateTxt) {
        const mMonth = dateTxt.match(/(\d{1,2})월/);
        const mDay = dateTxt.match(/(\d{1,2})일/);
        if (mMonth && mDay) {
          const gMonth = pad2(parseInt(mMonth[1], 10));
          const gDay = pad2(parseInt(mDay[1], 10));
          if (gMonth !== mm || gDay !== dd) {
            return { state: 'PAGE_OUTDATED_NEEDS_RELOAD', url };
          }
        }
      }

      const tag = gadget.querySelector('.gadget_header .basic_tag, .card_header .basic_tag');
      if (tag) {
        const tagCls = (tag.className || '').toLowerCase();
        const tagTxt = clean(tag.innerText);
        if (tagTxt === '휴게' || tagTxt === '외출') {
          badgeText = '휴게';
          apiStatus = tagTxt;
        } else if (tagCls.includes('positive') || tagTxt === '출근' || tagTxt === '업무' || tagTxt.includes('근무')) {
          badgeText = '근무중';
          apiStatus = tagTxt || 'ON';
        } else if (tagTxt === '퇴근' || tagTxt === '업무종료') {
          badgeText = '퇴근';
          apiStatus = tagTxt || 'OFF';
        } else if (tagCls.includes('neutral')) {
          badgeText = '퇴근';
          apiStatus = tagTxt || 'OFF';
        }
      }

      const workTypes = Array.from(gadget.querySelectorAll('.working_hours .work_type'));
      for (const wt of workTypes) {
        const tit = clean(wt.querySelector('.tit')?.innerText || '');
        const data = clean(wt.querySelector('.data')?.innerText || '');
        if (tit.includes('출근')) {
          const m = data.match(timeOnlyRe);
          if (m && !isLiveClockValue(m[0])) clockIn = m[0];
        } else if (tit.includes('퇴근')) {
          const m = data.match(timeOnlyRe);
          if (m && !isLiveClockValue(m[0])) {
            clockOut = m[0];
            clockOutExplicitlyUnset = false;
          } else if (unsetRe.test(data) && !clockOut) {
            clockOutExplicitlyUnset = true;
          }
        }
      }
    }

    // 전략 1: API 로그 분석
    if (apiLogs.length > 0) {
      let lockedLatestAttendRecord = Boolean(clockIn || clockOut);
      for (let i = apiLogs.length - 1; i >= 0; i--) {
        const entry = apiLogs[i];
        if (!entry || !entry.data) continue;

        if (entry.url && entry.url.includes('gadget/today') && entry.data?.data && !badgeText) {
          const gd = entry.data.data;
          const ws = clean(gd.workStatusName || '');
          const dwt = clean(gd.displayWorkType || '').toUpperCase();
          if (ws === '휴게' || ws === '외출') {
            badgeText = '휴게';
            apiStatus = ws;
          } else if (ws === '출근' || ws === '업무' || ws.includes('근무') || dwt === 'ON') {
            badgeText = '근무중';
            apiStatus = ws || dwt;
          } else if (ws === '퇴근' || ws === '업무종료' || dwt === 'OFF') {
            badgeText = '퇴근';
            apiStatus = ws || dwt;
          }
        }

        let entryHadAttendRecord = false;
        const visit = (obj) => {
          if (!obj || typeof obj !== 'object') return;
          if (Array.isArray(obj)) {
            obj.forEach(visit);
            return;
          }

          if (Array.isArray(obj.fixedBreakTimeList)) {
            obj.fixedBreakTimeList.forEach((b) => {
              if (b && b.breakStartTime && b.breakEndTime) {
                addBreakRange(b.breakStartTime, b.breakEndTime);
              }
            });
          }

          const dVal =
            obj.date ||
            obj.accrualDate ||
            obj.logDate ||
            obj.workDate ||
            obj.baseDate ||
            obj.targetDate ||
            obj.attndDate ||
            obj.solarDate;
          if (typeof dVal === 'string') {
            const dClean = dVal.slice(0, 10);
            if (
              /^\d{4}[-.]?\d{2}[-.]?\d{2}/.test(dClean) &&
              !dClean.includes(todayIso) &&
              !dClean.includes(todayDot) &&
              !dClean.includes(todayCompact)
            ) {
              return;
            }
          }

          if (
            obj.dailyWorkHoursDto &&
            typeof obj.dailyWorkHoursDto.sumWorkingHours === 'number' &&
            obj.dailyWorkHoursDto.sumWorkingHours > 0 &&
            !duration
          ) {
            const totalSec = obj.dailyWorkHoursDto.sumWorkingHours;
            const h = Math.floor(totalSec / 3600);
            const m = Math.floor((totalSec % 3600) / 60);
            duration = `${pad2(h)}:${pad2(m)}`;
          }

          if (!lockedLatestAttendRecord) {
            let inRaw =
              obj.startWorkTime ??
              obj.clockInTime ??
              obj.workInTime ??
              obj.attndInTime ??
              obj.inTime ??
              obj.checkInTime ??
              obj.realClockInTime;
            let outRaw =
              obj.endWorkTime ??
              obj.clockOutTime ??
              obj.workOutTime ??
              obj.attndOutTime ??
              obj.outTime ??
              obj.checkOutTime ??
              obj.realClockOutTime;
            const stRaw =
              obj.displayWorkType ??
              obj.workStatusName ??
              obj.workStatus ??
              obj.timelineStatus ??
              obj.attndStatus ??
              obj.workingStatus ??
              obj.statusName ??
              obj.stateName;

            inRaw = toLocalTimeHms(inRaw);
            outRaw = toLocalTimeHms(outRaw);

            if (typeof inRaw === 'string' && timeOnlyRe.test(inRaw) && !clockIn) {
              const m = inRaw.match(timeOnlyRe)[0];
              if (!isLiveClockValue(m)) {
                clockIn = m;
                entryHadAttendRecord = true;
              }
            }
            if (typeof outRaw === 'string') {
              if (timeOnlyRe.test(outRaw) && !outRaw.startsWith('00:00') && !clockOut) {
                const m = outRaw.match(timeOnlyRe)[0];
                if (!isLiveClockValue(m)) {
                  clockOut = m;
                  clockOutExplicitlyUnset = false;
                  entryHadAttendRecord = true;
                }
              } else if ((!outRaw || unsetRe.test(outRaw)) && !clockOut) {
                clockOutExplicitlyUnset = true;
              }
            } else if (inRaw && (outRaw === null || outRaw === undefined || outRaw === '') && !clockOut) {
              clockOutExplicitlyUnset = true;
            }

            if (typeof stRaw === 'string' && !apiStatus) {
              apiStatus = stRaw;
            }
          }

          for (const k of Object.keys(obj)) {
            if (typeof obj[k] === 'object') visit(obj[k]);
          }
        };
        try {
          visit(entry.data);
        } catch {}
        if (entryHadAttendRecord) {
          lockedLatestAttendRecord = true;
        }
      }
    }

    // 전략 2: DOM 탐색
    const isInsidePastTableRow = (el) => {
      const tr = el.closest('tr, .tb_row, .timeline_row, [class*="row"]');
      if (!tr) return false;
      const trText = clean(tr.innerText);
      const hasDatePrefix = /\b\d{2}\s*\([월화수목금토일]\)|\b\d{4}[-.]\d{2}[-.]\d{2}\b/.test(trText);
      if (!hasDatePrefix) return false;

      const isTodayRow =
        tr.classList.contains('today') ||
        tr.querySelector('.today, .badge_today, [class*="today"]') !== null ||
        trText.includes(todayIso) ||
        trText.includes(todayDot) ||
        trText.includes(`${mm}.${dd}`) ||
        trText.includes(`${mm}-${dd}`) ||
        new RegExp(`\\b${dd}\\s*\\([월화수목금토일]\\)`).test(trText);

      return !isTodayRow;
    };

    for (const doc of docs) {
      const inSelectors = [
        '#workInTime',
        '#clockInTime',
        '.work_in_time',
        '.clock_in_time',
        '[data-role="clockInTime"]',
        '[data-id="clockInTime"]'
      ];
      for (const sel of inSelectors) {
        const el = doc.querySelector(sel);
        if (el) {
          const m = clean(el.innerText).match(timeOnlyRe);
          if (m && !isLiveClockValue(m[0]) && !clockIn) clockIn = m[0];
        }
      }

      const outSelectors = [
        '#workOutTime',
        '#clockOutTime',
        '.work_out_time',
        '.clock_out_time',
        '[data-role="clockOutTime"]',
        '[data-id="clockOutTime"]'
      ];
      for (const sel of outSelectors) {
        const el = doc.querySelector(sel);
        if (el) {
          const t = clean(el.innerText);
          const m = t.match(timeOnlyRe);
          if (m && !isLiveClockValue(m[0]) && !clockOut) clockOut = m[0];
          else if (unsetRe.test(t)) clockOutExplicitlyUnset = true;
        }
      }

      const allNodes = Array.from(doc.querySelectorAll('dt, th, span, div, p, strong, label, li'));
      for (const el of allNodes) {
        if (isInsidePastTableRow(el)) continue;

        const ownText = clean(el.innerText);
        if (!ownText || ownText.length > 40) continue;

        if (/^(출근시간|출근시각|출근|업무시작)$/.test(ownText)) {
          const sib = el.nextElementSibling;
          if (sib) {
            const sibText = clean(sib.innerText);
            const m = sibText.match(timeOnlyRe);
            if (m && !isLiveClockValue(m[0]) && !clockIn) clockIn = m[0];
          }
        } else if (!clockIn) {
          const afterInMatch = ownText.match(
            /(?:출근시간|출근시각|출근|업무시작)\s*[:：]?\s*([01]\d|2[0-3]):[0-5]\d(:[0-5]\d)?/
          );
          if (afterInMatch) {
            const m = afterInMatch[0].match(timeOnlyRe);
            if (m && !isLiveClockValue(m[0])) clockIn = m[0];
          }
        }

        if (/^(퇴근시간|퇴근시각|퇴근|업무종료)$/.test(ownText)) {
          const sib = el.nextElementSibling;
          if (sib) {
            const sibText = clean(sib.innerText);
            const m = sibText.match(timeOnlyRe);
            if (m && !isLiveClockValue(m[0]) && !clockOut) clockOut = m[0];
            else if (unsetRe.test(sibText)) clockOutExplicitlyUnset = true;
          }
        } else if (!clockOut) {
          const afterOutMatch = ownText.match(
            /(?:퇴근시간|퇴근시각|퇴근|업무종료)\s*[:：]?\s*([01]\d|2[0-3]):[0-5]\d(:[0-5]\d)?/
          );
          if (afterOutMatch) {
            const m = afterOutMatch[0].match(timeOnlyRe);
            if (m && !isLiveClockValue(m[0])) clockOut = m[0];
          } else if (/(?:퇴근시간|퇴근시각|퇴근)\s*[:：]?\s*(미등록|--|-)/.test(ownText)) {
            clockOutExplicitlyUnset = true;
          }
        }

        if (/^(휴게시간|휴게)$/.test(ownText)) {
          const sib = el.nextElementSibling;
          if (sib) {
            const sibText = clean(sib.innerText);
            const rangeMatches = sibText.matchAll(/([01]\d|2[0-3]):[0-5]\d\s*~\s*([01]\d|2[0-3]):[0-5]\d/g);
            for (const rm of rangeMatches) {
              addBreakRange(rm[0].split('~')[0], rm[0].split('~')[1]);
            }
          }
        }

        if (/^(총 근무시간|총근무시간|인정근무시간)$/.test(ownText) && !duration) {
          const sib = el.nextElementSibling;
          if (sib) {
            const sibText = clean(sib.innerText);
            const hmMatch = sibText.match(/(\d+)\s*h\s*(\d+)\s*m/i) || sibText.match(/(\d+)\s*시간\s*(\d+)\s*분/);
            if (hmMatch) {
              const h = parseInt(hmMatch[1], 10);
              const m = parseInt(hmMatch[2], 10);
              if (h > 0 || m > 0) {
                duration = `${pad2(h)}:${pad2(m)}`;
              }
            }
          }
        }
      }

      const todayRows = Array.from(doc.querySelectorAll('tr.today, .today_row, .tb_attend .today'));
      for (const row of todayRows) {
        const rowToCheck = row.closest('tr') || row;
        const times = (clean(rowToCheck.innerText).match(/\b([01]\d|2[0-3]):[0-5]\d(:[0-5]\d)?\b/g) || []).filter(
          (t) => !isLiveClockValue(t)
        );
        if (times.length === 1 && !clockIn) {
          clockIn = times[0];
          clockOutExplicitlyUnset = true;
        } else if (times.length >= 2) {
          if (!clockIn) clockIn = times[0];
          if (!clockOut && !clockOutExplicitlyUnset) clockOut = times[1];
        }
      }

      const statusEls = Array.from(
        doc.querySelectorAll(
          'select option:checked, .gadget_header .basic_tag .txt, .card_header .basic_tag .txt, .basic_tag .txt, .state, .status, .badge, .chip, .txt_state, .btn_state'
        )
      );
      for (const el of statusEls) {
        if (el.tagName !== 'OPTION' && el.offsetParent === null) continue;
        if (el.closest('ul, .layer_transition, .dropdown, [style*="display: none"], [style*="display:none"]')) continue;
        if (isInsidePastTableRow(el)) continue;

        const t = clean(el.innerText);
        if (!t || t.length > 12) continue;

        if (['근무중', '근무 중', '업무중', '업무 중', '정상근무', '연장근무', '외근', '출장', '출근'].includes(t)) {
          badgeText = t;
          break;
        }
        if (['퇴근', '업무종료', '업무 종료', '출근전', '출근 전', '미출근'].includes(t)) {
          badgeText = t;
        }
      }
    }

    let clockInBtnFound = false;
    let clockInBtnDisabled = false;
    let clockOutBtnFound = false;
    let clockOutBtnDisabled = false;

    for (const doc of docs) {
      const buttons = Array.from(
        doc.querySelectorAll('button, a, span[role="button"], div[role="button"], #workIn, #workOut, #clockIn, #clockOut')
      );
      for (const btn of buttons) {
        const t = clean(btn.innerText);
        const id = (btn.id || '').toLowerCase();
        const cls = ((btn.className || '') + ' ' + (btn.parentElement?.className || '')).toLowerCase();
        const isDisabled =
          btn.disabled ||
          cls.includes('disabled') ||
          cls.includes('disable') ||
          cls.includes('off') ||
          cls.includes('done') ||
          btn.getAttribute('aria-disabled') === 'true';

        if (id === 'workin' || id === 'clockin' || t.startsWith('출근하기') || t === '출근') {
          clockInBtnFound = true;
          if (isDisabled) clockInBtnDisabled = true;
          const m = t.match(timeOnlyRe);
          if (m && !isLiveClockValue(m[0]) && !clockIn) clockIn = m[0];
        }
        if (id === 'workout' || id === 'clockout' || t.startsWith('퇴근하기') || t === '퇴근') {
          clockOutBtnFound = true;
          if (isDisabled) clockOutBtnDisabled = true;
          const m = t.match(timeOnlyRe);
          if (m && !isLiveClockValue(m[0]) && !clockOut) clockOut = m[0];
        }
      }
    }

    if (clockOutExplicitlyUnset && !clockOut) {
      clockOut = null;
    }

    const hasValidClockIn = Boolean(clockIn && !clockIn.startsWith('00:00'));
    const hasValidClockOut = Boolean(clockOut && !clockOut.startsWith('00:00'));

    let state = 'UNKNOWN';

    const combinedStatus = ((apiStatus || '') + ' ' + (badgeText || '')).toUpperCase();
    const isBreakStatus =
      combinedStatus.includes('휴게') || combinedStatus.includes('BREAK') || combinedStatus.includes('외출');
    const isWorkStatus =
      combinedStatus.includes('WORKING') ||
      combinedStatus.includes('WORK_IN') ||
      combinedStatus.includes('ON_WORK') ||
      combinedStatus.includes('근무중') ||
      combinedStatus.includes('근무 중') ||
      combinedStatus.includes('업무중') ||
      combinedStatus.includes('업무 중') ||
      combinedStatus.includes('업무') ||
      combinedStatus === 'ON' ||
      combinedStatus.includes(' ON') ||
      combinedStatus.includes('ON ') ||
      combinedStatus.includes('출근');

    if (isBreakStatus) {
      state = 'BREAK';
    } else if (isWorkStatus && !combinedStatus.includes('출근전') && !combinedStatus.includes('출근 전')) {
      state = 'WORKING';
    } else if (clockInBtnFound && clockInBtnDisabled && clockOutBtnFound && !clockOutBtnDisabled && !hasValidClockOut) {
      state = 'WORKING';
    } else if (hasValidClockIn && !hasValidClockOut) {
      state = 'WORKING';
    } else if (hasValidClockOut || (clockInBtnFound && clockInBtnDisabled && clockOutBtnFound && clockOutBtnDisabled)) {
      state = 'OFF_WORK';
    } else if (clockInBtnFound && !clockInBtnDisabled) {
      state = 'OFF_WORK';
    } else {
      if (
        combinedStatus.includes('WORK_OUT') ||
        combinedStatus.includes('OFF_WORK') ||
        combinedStatus.includes('OFF') ||
        combinedStatus.includes('업무종료') ||
        combinedStatus.includes('출근전') ||
        combinedStatus.includes('퇴근')
      ) {
        state = 'OFF_WORK';
      } else {
        state = 'LOADING';
      }
    }

    const todayGadgetDataObj = [...apiLogs].reverse().find((l) => (l.url || '').includes('gadget/today'))?.data || null;
    const canClockIn = Boolean(
      todayGadgetDataObj?.data?.clockInWorkStatusId || (clockInBtnFound && !clockInBtnDisabled)
    );

    let canResumeWork = false;
    const ableList = todayGadgetDataObj?.data?.ableWorkStatusList || [];
    if (Array.isArray(ableList) && ableList.some((item) => (item.workStatusName || '').includes('업무'))) {
      canResumeWork = true;
    }

    if (!canResumeWork) {
      for (const doc of docs) {
        const items = Array.from(
          doc.querySelectorAll('.wrap_lnb_btn .menu_item, .select_list .menu_item, .list_menu button, .attend_btn button')
        );
        for (const it of items) {
          const t = clean(it.innerText);
          if ((t === '업무' || t.startsWith('업무') || t === '정상근무' || t.includes('복귀')) && !it.disabled) {
            canResumeWork = true;
            break;
          }
        }
        if (canResumeWork) break;
      }
    }

    if (!canResumeWork && clockInBtnFound && clockInBtnDisabled) {
      const hasChangeBtn = Boolean(document.querySelector('.wrap_lnb_btn button, .attend_btn .wrap_lnb_btn button'));
      if (hasChangeBtn) {
        canResumeWork = true;
      }
    }

    if (canClockIn) {
      canResumeWork = false;
    }

    // 사용자 휴게 구간 계산
    const historyEvents = [];
    const addHistoryEvent = (hm, label) => {
      if (!hm || !label) return;
      let kind = 'WORK';
      if (label.includes('휴게') || label.includes('외출')) {
        kind = 'BREAK';
      } else if (label.includes('퇴근') || label.includes('업무종료') || label.includes('종료')) {
        kind = 'OUT';
      }
      if (!historyEvents.some((e) => e.time === hm && e.kind === kind)) {
        historyEvents.push({ time: hm, kind, label });
      }
    };

    const histRe =
      /^([01]\d|2[0-3]):([0-5]\d)(?::[0-5]\d)?\s*(출근|업무시작|업무|정상근무|근무|복귀|연장근무|외근|출장|휴게|외출|퇴근|업무종료)$/;
    for (const doc of docs) {
      const histNodes = Array.from(doc.querySelectorAll('li, .work_stop, div.txt'));
      for (const el of histNodes) {
        if (isInsidePastTableRow(el)) continue;
        const t = clean(el.innerText);
        const m = t.match(histRe);
        if (m) {
          addHistoryEvent(`${m[1]}:${m[2]}`, m[3]);
        }
      }
    }

    for (let i = apiLogs.length - 1; i >= 0; i--) {
      const entry = apiLogs[i];
      if (!entry || !entry.url || !entry.url.includes(`timeline/${todayIso}`)) continue;
      const visitTimeline = (obj) => {
        if (!obj || typeof obj !== 'object') return;
        if (Array.isArray(obj)) {
          obj.forEach(visitTimeline);
          return;
        }
        const rawTime = obj.checkTime ?? obj.logTime ?? obj.changeTime ?? obj.startTime ?? obj.attndTime;
        const rawLabel = obj.workStatusName ?? obj.statusName ?? obj.displayWorkType ?? obj.stateName;
        if (typeof rawTime === 'string' && typeof rawLabel === 'string') {
          const tm = rawTime.match(/([01]\d|2[0-3]):([0-5]\d)/);
          if (
            tm &&
            /^(출근|업무시작|업무|정상근무|근무|복귀|연장근무|외근|출장|휴게|외출|퇴근|업무종료)/.test(
              rawLabel.trim()
            )
          ) {
            addHistoryEvent(`${tm[1]}:${tm[2]}`, rawLabel.trim());
          }
        }
        for (const k of Object.keys(obj)) {
          if (typeof obj[k] === 'object') visitTimeline(obj[k]);
        }
      };
      try {
        visitTimeline(entry.data);
      } catch {}
      break;
    }

    historyEvents.sort((a, b) => a.time.localeCompare(b.time));

    const userBreakRangesSet = new Set();
    let activeBreakStart = null;
    let openBreakStart = null;
    let lastOutTime = null;

    for (const ev of historyEvents) {
      if (ev.kind === 'BREAK') {
        if (!openBreakStart) {
          openBreakStart = ev.time;
        }
      } else if (ev.kind === 'WORK') {
        if (openBreakStart) {
          if (ev.time > openBreakStart) {
            userBreakRangesSet.add(`${openBreakStart}~${ev.time}`);
          }
          openBreakStart = null;
        } else if (lastOutTime) {
          if (ev.time > lastOutTime) {
            userBreakRangesSet.add(`${lastOutTime}~${ev.time}`);
          }
          lastOutTime = null;
        }
      } else if (ev.kind === 'OUT') {
        if (openBreakStart) {
          if (ev.time > openBreakStart) {
            userBreakRangesSet.add(`${openBreakStart}~${ev.time}`);
          }
          openBreakStart = null;
        }
        lastOutTime = ev.time;
      }
    }

    if (openBreakStart) {
      if (state === 'OFF_WORK' && clockOut) {
        const outHm = clockOut.slice(0, 5);
        if (outHm > openBreakStart) {
          userBreakRangesSet.add(`${openBreakStart}~${outHm}`);
        }
        openBreakStart = null;
      } else if (state === 'BREAK') {
        activeBreakStart = openBreakStart;
      }
    }

    return {
      isLoginPage: false,
      url,
      state,
      clockIn,
      clockOut,
      clockOutExplicitlyUnset,
      duration,
      breakRanges: Array.from(breakRangesSet),
      userBreakRanges: Array.from(userBreakRangesSet),
      activeBreakStart,
      badgeText,
      apiStatus,
      canClockIn,
      canResumeWork,
      clockInBtnFound,
      clockInBtnDisabled,
      clockOutBtnFound,
      clockOutBtnDisabled
    };
  };

  const sendProbeToBackground = (probe) => {
    try {
      if (!probe) return;
      if (probe.state === 'LOADING' || probe.state === 'UNKNOWN') return;
      chrome.runtime.sendMessage({ type: 'WORKDOT_PROBE', payload: probe }).catch(() => {});
    } catch {}
  };

  const scheduleProbe = (delayMs = 400) => {
    if (probeTimer) clearTimeout(probeTimer);
    probeTimer = setTimeout(async () => {
      await ensureTodayGadgetApiData(false);
      const probe = runProbe();
      sendProbeToBackground(probe);
    }, delayMs);
  };

  const dismissBlockingPopups = () => {
    let count = 0;
    const closeBtnSelectors = [
      '.layer_notice .btn_layer_x',
      '.notice_popup .close',
      '.notice_popup .btn_layer_x',
      '.survey_popup .close',
      '.survey_popup .btn_layer_x',
      '[data-role="surveyClose"]',
      '.btn_popup_close'
    ];
    for (const sel of closeBtnSelectors) {
      document.querySelectorAll(sel).forEach((el) => {
        if (
          el.closest('.layer_appr, [data-app="approval"], [id*="approval"], .appr_line_wrap, .approval_modal, .org_tree')
        ) {
          return;
        }
        try {
          el.click();
          count++;
        } catch {}
      });
    }
    document.querySelectorAll('.layer_dimm, .dimm, .layer_backdrop, .modal-backdrop, [class*="dimm"]').forEach((dim) => {
      if (!document.querySelector('.layer_normal, .layer_doc, .layer_appr, .approval_modal, [data-app="approval"]')) {
        try {
          dim.remove();
          count++;
        } catch {}
      }
    });
    return count;
  };

  const triggerClockIn = () => {
    const gadgetBtns = Array.from(
      document.querySelectorAll('.lnb_gadget.gadget_attend .attend_btn button, .attend_card .attend_btn button, .attend_btn button')
    );
    for (const btn of gadgetBtns) {
      const t = clean(btn.innerText);
      if (t === '출근하기' || t.startsWith('출근하기') || t === '출근' || t === '업무시작') {
        if (btn.disabled || btn.classList.contains('disabled')) return 'DISABLED:' + t;
        btn.click();
        return 'OK:GADGET:' + t;
      }
    }

    const direct = document.querySelector('#workIn, #clockIn, [data-role="clockIn"], [data-action="clockIn"], .btn_work_in');
    if (direct) {
      if (direct.disabled || direct.classList.contains('disabled')) return 'DISABLED:DIRECT';
      direct.click();
      return 'OK:DIRECT';
    }

    const candidates = Array.from(document.querySelectorAll('button, a, [role="button"]'));
    for (const el of candidates) {
      if (el.offsetParent === null) continue;
      const t = clean(el.innerText);
      if (t === '출근하기' || t.startsWith('출근하기') || t === '업무시작') {
        if (el.disabled || el.classList.contains('disabled')) return 'DISABLED:' + t;
        el.click();
        return 'OK:' + t;
      }
    }
    return 'NOT_FOUND';
  };

  const triggerClockOut = () => {
    const gadgetBtns = Array.from(
      document.querySelectorAll('.lnb_gadget.gadget_attend .attend_btn button, .attend_card .attend_btn button, .attend_btn button')
    );
    for (const btn of gadgetBtns) {
      const t = clean(btn.innerText);
      if (t === '퇴근하기' || t.startsWith('퇴근하기') || t === '퇴근' || t === '업무종료') {
        if (btn.disabled || btn.classList.contains('disabled')) return 'DISABLED:' + t;
        btn.click();
        return 'OK:GADGET:' + t;
      }
    }

    const direct = document.querySelector('#workOut, #clockOut, [data-role="clockOut"], [data-action="clockOut"], .btn_work_out');
    if (direct) {
      direct.click();
      return 'OK:DIRECT';
    }

    const candidates = Array.from(document.querySelectorAll('button, a, [role="button"]'));
    for (const el of candidates) {
      if (el.offsetParent === null) continue;
      const t = clean(el.innerText);
      if (t === '퇴근하기' || t.startsWith('퇴근하기') || t === '업무종료') {
        if (el.disabled || el.classList.contains('disabled')) return 'DISABLED:' + t;
        el.click();
        return 'OK:' + t;
      }
    }
    return 'NOT_FOUND';
  };

  const triggerResumeWork = () => {
    const gadget = document.querySelector('.lnb_gadget.gadget_attend, .attend_card');
    const curTag = gadget ? gadget.querySelector('.gadget_header .basic_tag .txt, .card_header .basic_tag .txt') : null;
    if (curTag && (clean(curTag.innerText) === '업무' || clean(curTag.innerText) === '근무중')) {
      return 'ALREADY_WORKING';
    }

    const directBtns = Array.from(document.querySelectorAll('.attend_btn button, .lnb_gadget button, button'));
    for (const btn of directBtns) {
      const t = clean(btn.innerText);
      if (t === '업무복귀' || t === '업무 시작' || t === '근무재개' || t === '업무재개' || t === '복귀') {
        if (!btn.disabled) {
          btn.click();
          try {
            btn.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
          } catch {}
          return 'OK:DIRECT_RETURN:' + t;
        }
      }
    }

    const findWorkItem = () => {
      const items = Array.from(
        document.querySelectorAll('.wrap_lnb_btn .menu_item, .select_list .menu_item, .list_menu button, [aria-controls="settings-modal"]')
      );
      return items.find((el) => {
        const txtSpan = el.querySelector('.critical .txt, .txt');
        const spanText = clean(txtSpan ? txtSpan.innerText : '');
        if (spanText === '업무' || spanText.startsWith('업무')) return true;
        const fullText = clean(el.innerText);
        return fullText.includes('업무') || fullText.includes('정상근무') || fullText.includes('복귀');
      });
    };

    let workItem = findWorkItem();
    if (!workItem || workItem.offsetParent === null) {
      const changeBtn = document.querySelector('.wrap_lnb_btn button, .attend_btn .wrap_lnb_btn button');
      if (changeBtn) changeBtn.click();
      workItem = findWorkItem();
    }

    if (workItem) {
      if (workItem.disabled) return 'DISABLED:업무';
      workItem.click();
      try {
        workItem.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
      } catch {}
      return 'OK:WORK_CLICKED';
    }
    return 'NOT_FOUND:WORK_BTN';
  };

  const triggerBreakIn = () => {
    const gadget = document.querySelector('.lnb_gadget.gadget_attend, .attend_card');
    const curTag = gadget ? gadget.querySelector('.gadget_header .basic_tag .txt, .card_header .basic_tag .txt') : null;
    if (curTag && clean(curTag.innerText) === '휴게') {
      return 'ALREADY_BREAK';
    }

    const findBreakBtn = () =>
      Array.from(
        document.querySelectorAll('.wrap_lnb_btn .menu_item, .select_list .menu_item, .list_menu button, .attend_btn button')
      ).find((el) => {
        const t = clean(el.innerText);
        return t === '휴게' || t.startsWith('휴게');
      });

    let breakBtn = findBreakBtn();
    if (!breakBtn) {
      const triggerBtn = document.querySelector('.wrap_lnb_btn button, .attend_btn .wrap_lnb_btn button');
      if (triggerBtn) triggerBtn.click();
      breakBtn = findBreakBtn();
    }

    if (breakBtn) {
      if (breakBtn.disabled) return 'DISABLED:휴게';
      breakBtn.click();
      return 'OK:BREAK_CLICKED';
    }
    return 'NOT_FOUND:BREAK_BTN';
  };

  const triggerBreakOut = () => {
    const gadget = document.querySelector('.lnb_gadget.gadget_attend, .attend_card');
    const curTag = gadget ? gadget.querySelector('.gadget_header .basic_tag .txt, .card_header .basic_tag .txt') : null;
    if (curTag && (clean(curTag.innerText) === '업무' || clean(curTag.innerText) === '근무중')) {
      return 'ALREADY_WORKING';
    }

    const directBtns = Array.from(document.querySelectorAll('.attend_btn button, .lnb_gadget button, button'));
    for (const btn of directBtns) {
      const t = clean(btn.innerText);
      if (t === '업무복귀' || t === '업무 시작' || t === '근무재개' || t === '업무재개' || t === '복귀') {
        if (!btn.disabled) {
          btn.click();
          return 'OK:DIRECT_RETURN:' + t;
        }
      }
    }

    const changeBtn = document.querySelector('.wrap_lnb_btn button, .attend_btn .wrap_lnb_btn button');
    if (changeBtn) changeBtn.click();

    const items = Array.from(
      document.querySelectorAll('.wrap_lnb_btn .menu_item, .select_list .menu_item, .list_menu button, .attend_btn button')
    );
    const workItem = items.find((el) => {
      const t = clean(el.innerText);
      return t === '업무' || t.startsWith('업무') || t === '정상근무' || t.includes('복귀');
    });

    if (workItem) {
      if (workItem.disabled) return 'DISABLED:업무';
      workItem.click();
      return 'OK:WORK_CLICKED';
    }
    return 'NOT_FOUND:WORK_BTN';
  };

  const clickConfirmModal = () => {
    const dopDialog = document.querySelector('.dop_dialog.open, .dop_dialog, [role="dialog"], #settings-modal, .go_popup');
    if (dopDialog) {
      const radios = Array.from(dopDialog.querySelectorAll('.dop_radio input[type="radio"], input[type="radio"]'));
      if (radios.length > 0 && !radios.some((r) => r.checked)) {
        radios[0].click();
      }

      const majorBtn = dopDialog.querySelector(
        '.popup_btn_area button.solid.major, button.solid.major, .btn_major, .btn_major_s'
      );
      if (majorBtn && !majorBtn.disabled) {
        majorBtn.click();
        try {
          majorBtn.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
        } catch {}
        return 'CONFIRMED:DOP_DIALOG';
      }

      const btns = Array.from(dopDialog.querySelectorAll('.popup_btn_area button, button, a.btn'));
      for (const btn of btns) {
        const t = clean(btn.innerText);
        if (
          (t === '확인' || t === '예' || t === '변경' || t === '출근' || t === '퇴근' || t === '휴게' || t === '업무') &&
          !btn.disabled
        ) {
          btn.click();
          try {
            btn.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true }));
          } catch {}
          return 'CONFIRMED:' + t;
        }
      }
    }

    const modalBtns = Array.from(
      document.querySelectorAll(
        '.go_popup button, .go_popup a.btn_major_s, .modal button, .layer_normal a.btn_major_s, button.btn_major, a.btn_major'
      )
    );
    for (const btn of modalBtns) {
      const t = clean(btn.innerText);
      if (t === '확인' || t === '예' || t === '변경' || t === '출근' || t === '퇴근' || t === '휴게' || t === '업무') {
        btn.click();
        return 'CONFIRMED';
      }
    }
    return 'NO_MODAL';
  };

  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

  const executeActionAsync = async (action) => {
    const initialProbe = runProbe();
    if (initialProbe.isLoginPage) {
      return {
        success: false,
        needsLogin: true,
        message: '크롬에서 다우오피스 로그인이 필요합니다.',
        probe: initialProbe
      };
    }

    dismissBlockingPopups();

    let result = 'UNKNOWN';
    if (action === 'CLOCK_IN') result = triggerClockIn();
    else if (action === 'CLOCK_OUT') result = triggerClockOut();
    else if (action === 'RESUME_WORK') result = triggerResumeWork();
    else if (action === 'BREAK_IN') result = triggerBreakIn();
    else if (action === 'BREAK_OUT') result = triggerBreakOut();
    else return { success: false, needsLogin: false, message: `알 수 없는 명령: ${action}` };

    if (result.startsWith('OK:')) {
      await sleep(600);
      const modalRes = clickConfirmModal();
      if (modalRes.startsWith('NEEDS_USER_INPUT')) {
        return {
          success: false,
          needsLogin: false,
          message: '다우오피스 추가 확인(근무지 선택 등)이 필요합니다.'
        };
      }
      if (action === 'RESUME_WORK') {
        await sleep(500);
        clickConfirmModal();
      }
      await sleep(1000);
      await ensureTodayGadgetApiData(true);
      const probe = runProbe();
      return { success: true, needsLogin: false, message: '처리 완료', probe };
    }

    if (result.startsWith('DISABLED:') || result.startsWith('ALREADY_')) {
      await ensureTodayGadgetApiData(true);
      const probe = runProbe();
      return { success: true, needsLogin: false, message: result, probe };
    }

    return {
      success: false,
      needsLogin: false,
      message: `다우오피스 페이지에서 버튼을 찾지 못했습니다 (${result}).`
    };
  };

  const AUTO_LOGIN_STORAGE_KEY = 'workdotAutoLogin';
  const MANUAL_LOGOUT_TS_KEY = 'workdot_manual_logout_ts';
  const AUTO_LOGIN_LAST_TS_KEY = 'workdot_auto_login_last_ts';
  let autoLoginInFlight = false;

  const isVisibleElement = (el) => {
    if (!el) return false;
    try {
      const style = window.getComputedStyle(el);
      if (style.display === 'none' || style.visibility === 'hidden' || style.opacity === '0') {
        return false;
      }
      return el.offsetParent !== null || el.getBoundingClientRect().height > 0;
    } catch {
      return Boolean(el.offsetParent);
    }
  };

  const getAutoLoginConfig = () =>
    new Promise((resolve) => {
      try {
        if (!chrome.storage?.local) {
          resolve(null);
          return;
        }
        chrome.storage.local.get([AUTO_LOGIN_STORAGE_KEY], (result) => {
          if (chrome.runtime.lastError) {
            resolve(null);
            return;
          }
          resolve(result?.[AUTO_LOGIN_STORAGE_KEY] || null);
        });
      } catch {
        resolve(null);
      }
    });

  const findLoginFormInputs = () => {
    const hasEhrAttendUi = Boolean(
      document.querySelector('.lnb_gadget.gadget_attend, .attend_card, #timelineClock, .wrap_today_time')
    );
    if (hasEhrAttendUi) return null;

    const passCandidates = Array.from(
      document.querySelectorAll('input[type="password"], #password, input[name="password"]')
    );
    const passInput = passCandidates.find((el) => isVisibleElement(el));
    if (!passInput) return null;

    const userCandidates = Array.from(
      document.querySelectorAll(
        '#username, #userId, #loginId, input[name="username"], input[name="userId"], input[type="text"], input[type="email"]'
      )
    );
    const userInput = userCandidates.find((el) => el !== passInput && isVisibleElement(el));
    if (!userInput) return null;

    return { userInput, passInput };
  };

  const hasLoginErrorOrCaptcha = () => {
    const captchaEl = document.querySelector(
      'input[name*="captcha" i], input[id*="captcha" i], img[src*="captcha" i], #captcha, .captcha'
    );
    if (captchaEl && isVisibleElement(captchaEl)) {
      return true;
    }

    const errorSelectors =
      '.error, .alert, .msg_error, .login_error, .txt_error, .err_msg, .go_alert, .layer_alert, [role="alert"]';
    const errNodes = Array.from(document.querySelectorAll(errorSelectors));
    const errPattern = /(일치하지|틀렸|로그인\s*실패|인증\s*실패|잠금|잠겼|보안문자|횟수\s*초과|계정.*제한|불일치)/;
    for (const node of errNodes) {
      if (!isVisibleElement(node)) continue;
      const txt = clean(node.innerText);
      if (txt && errPattern.test(txt)) {
        return true;
      }
    }
    return false;
  };

  const setNativeInputValue = (el, val) => {
    const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value')?.set;
    if (setter) setter.call(el, val);
    else el.value = val;
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
  };

  const tryAutoLoginAsync = async (force = false) => {
    if (autoLoginInFlight) return { ok: false, reason: 'IN_FLIGHT' };
    autoLoginInFlight = true;

    try {
      const cfg = await getAutoLoginConfig();
      if (!cfg || !cfg.enabled || !cfg.username || !cfg.password) {
        return { ok: false, reason: 'DISABLED' };
      }

      const inputs = findLoginFormInputs();
      if (!inputs) {
        return { ok: false, reason: 'NO_FORM' };
      }

      const now = Date.now();
      let manualLogoutTs = 0;
      let lastAttemptTs = 0;
      try {
        manualLogoutTs = Number(sessionStorage.getItem(MANUAL_LOGOUT_TS_KEY) || '0');
        lastAttemptTs = Number(sessionStorage.getItem(AUTO_LOGIN_LAST_TS_KEY) || '0');
      } catch {}

      if (!force) {
        if (manualLogoutTs > 0 && now - manualLogoutTs < 60000) {
          return { ok: false, reason: 'MANUAL_LOGOUT_COOLDOWN' };
        }
        if (lastAttemptTs > 0 && now - lastAttemptTs < 15000) {
          return { ok: false, reason: 'ATTEMPT_COOLDOWN' };
        }
      } else {
        if (lastAttemptTs > 0 && now - lastAttemptTs < 3000) {
          return { ok: false, reason: 'FORCE_DEBOUNCE' };
        }
      }

      if (hasLoginErrorOrCaptcha()) {
        return { ok: false, reason: 'ERROR_OR_CAPTCHA' };
      }

      setNativeInputValue(inputs.userInput, cfg.username);
      setNativeInputValue(inputs.passInput, cfg.password);

      try {
        sessionStorage.setItem(AUTO_LOGIN_LAST_TS_KEY, String(Date.now()));
        if (force) {
          sessionStorage.removeItem(MANUAL_LOGOUT_TS_KEY);
        }
      } catch {}

      if (cfg.autoSubmit === false) {
        try {
          inputs.passInput.focus();
        } catch {}
        return { ok: true, status: 'FILLED_ONLY' };
      }

      await sleep(120);

      const loginBtn = document.querySelector(
        '#login_submit, #btnLogin, .btn_login, button[type="submit"], input[type="submit"], a.btn_login'
      );
      if (loginBtn && isVisibleElement(loginBtn)) {
        loginBtn.click();
        return { ok: true, status: 'SUBMITTED' };
      }

      const candidates = Array.from(document.querySelectorAll('button, a, span, div[role="button"]'));
      for (const c of candidates) {
        if (isVisibleElement(c) && clean(c.innerText) === '로그인') {
          c.click();
          return { ok: true, status: 'SUBMITTED_TEXT' };
        }
      }

      const form = inputs.passInput.closest('form');
      if (form) {
        form.submit();
        return { ok: true, status: 'FORM_SUBMITTED' };
      }

      return { ok: true, status: 'FILLED_NO_BTN' };
    } finally {
      autoLoginInFlight = false;
    }
  };

  // 사용자가 직접 로그아웃을 클릭한 경우 즉시 재로그인되지 않도록 60초 쿨다운 기록
  document.addEventListener(
    'click',
    (e) => {
      try {
        const target = e.target?.closest?.('a, button, span, li, div[role="button"]');
        if (!target) return;
        const href = (target.getAttribute?.('href') || '').toLowerCase();
        const text = clean(target.innerText);
        if (
          href.includes('logout') ||
          target.classList?.contains('btn_logout') ||
          text === '로그아웃'
        ) {
          sessionStorage.setItem(MANUAL_LOGOUT_TS_KEY, String(Date.now()));
        }
      } catch {}
    },
    true
  );

  try {
    chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
      if (!msg || typeof msg !== 'object') return false;

      if (msg.type === 'WORKDOT_RUN_PROBE') {
        (async () => {
          await ensureTodayGadgetApiData(Boolean(msg.forceFetch));
          sendResponse(runProbe());
        })();
        return true;
      }

      if (msg.type === 'WORKDOT_EXEC_ACTION') {
        executeActionAsync(msg.action)
          .then((res) => sendResponse(res))
          .catch((err) =>
            sendResponse({ success: false, needsLogin: false, message: err?.message || '실행 오류' })
          );
        return true;
      }

      if (msg.type === 'WORKDOT_TRY_AUTO_LOGIN') {
        tryAutoLoginAsync(Boolean(msg.force))
          .then((res) => sendResponse(res))
          .catch(() => sendResponse({ ok: false, reason: 'ERROR' }));
        return true;
      }

      if (msg.type === 'WORKDOT_EXTRACT_MONTHLY') {
        fetchDashboardInPageContext(msg.yearMonth)
          .then((res) => sendResponse(res))
          .catch((err) =>
            sendResponse({
              days: [],
              calendarEvents: [],
              calendars: [],
              discoveredMonthlyApiUrl: null,
              error: err?.message || 'extract error'
            })
          );
        return true;
      }

      return false;
    });
  } catch {}

  const parseDurationToMinutes = (raw) => {
    if (typeof raw === 'number' && isFinite(raw) && raw > 0) {
      // DaouOffice sumWorkingHours is usually in seconds (e.g. 28800 = 8h).
      // Values > 1440 are seconds (or ms if > 100000).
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

  const normalizeIsoDate = (raw, fallbackYearMonth) => {
    if (typeof raw !== 'string') return null;
    const s = raw.trim();
    let m = s.match(/(\d{4})[-./](\d{1,2})[-./](\d{1,2})/);
    if (m) return `${m[1]}-${pad2(parseInt(m[2], 10))}-${pad2(parseInt(m[3], 10))}`;
    m = s.match(/^(\d{4})(\d{2})(\d{2})$/);
    if (m) return `${m[1]}-${m[2]}-${m[3]}`;
    if (fallbackYearMonth) {
      const [fy, fm] = fallbackYearMonth.split('-');
      m = s.match(/(?:^|\s)(\d{1,2})\.(\d{1,2})(?:\s|\(|$)/);
      if (m && pad2(parseInt(m[1], 10)) === fm) {
        return `${fy}-${fm}-${pad2(parseInt(m[2], 10))}`;
      }
      m = s.match(/^(\d{1,2})\s*\([월화수목금토일]\)/);
      if (m) {
        const d = parseInt(m[1], 10);
        if (d >= 1 && d <= 31) return `${fy}-${fm}-${pad2(d)}`;
      }
    }
    return null;
  };

  const extractMonthlyDataFromPage = (requestedYearMonth) => {
    const now = new Date();
    const ym =
      requestedYearMonth && /^\d{4}-\d{2}$/.test(requestedYearMonth)
        ? requestedYearMonth
        : `${now.getFullYear()}-${pad2(now.getMonth() + 1)}`;

    const dayMap = new Map();
    let discoveredMonthlyApiUrl = null;
    let bestApiCount = 0;

    const upsertDay = (date, patch) => {
      if (!date || !date.startsWith(ym)) return;
      const cur = dayMap.get(date) || {
        date,
        clockIn: null,
        clockOut: null,
        workedMinutes: 0,
        isHoliday: false,
        holidayName: null,
        leaveLabel: null,
        statusLabel: null
      };
      if (patch.clockIn && !cur.clockIn) cur.clockIn = patch.clockIn;
      if (patch.clockOut && !cur.clockOut) cur.clockOut = patch.clockOut;
      if (typeof patch.workedMinutes === 'number' && patch.workedMinutes > cur.workedMinutes) {
        cur.workedMinutes = patch.workedMinutes;
      }
      if (typeof patch.unApprovedOvertimeMinutes === 'number' && patch.unApprovedOvertimeMinutes > cur.unApprovedOvertimeMinutes) {
        cur.unApprovedOvertimeMinutes = patch.unApprovedOvertimeMinutes;
      }
      if (patch.isHoliday) cur.isHoliday = true;
      if (patch.holidayName && !cur.holidayName) cur.holidayName = patch.holidayName;
      if (patch.leaveLabel && !cur.leaveLabel) cur.leaveLabel = patch.leaveLabel;
      if (patch.statusLabel && !cur.statusLabel) cur.statusLabel = patch.statusLabel;
      dayMap.set(date, cur);
    };

    const detectLeaveOrHolidayFromLabel = (label) => {
      if (!label) return { isHoliday: false, holidayName: null, leaveLabel: null };
      const t = clean(label);
      let isHoliday = false;
      let holidayName = null;
      let leaveLabel = null;
      if (/(놀금|지정\s*휴일|공휴일|대체공휴일|임시공휴일|창립기념일|전사\s*휴무|회사\s*휴무|휴일|휴무)/.test(t)) {
        isHoliday = true;
        holidayName = t;
      }
      if (/(반반차|오전반차|오후반차|반차|연차|월차|휴가|병가|경조|포상휴가|대체휴가)/.test(t)) {
        leaveLabel = t;
      }
      return { isHoliday, holidayName, leaveLabel };
    };

    // 1. Scan intercepted API logs
    for (let i = apiLogs.length - 1; i >= 0; i--) {
      const entry = apiLogs[i];
      if (!entry || !entry.data) continue;
      const foundDatesInEntry = new Set();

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
          obj.date ??
          obj.day;

        const isoDate = normalizeIsoDate(String(rawDate || ''), ym);
        if (isoDate && isoDate.startsWith(ym)) {
          const inRaw = toLocalTimeHms(
            obj.startWorkTime ??
              obj.clockInTime ??
              obj.workInTime ??
              obj.attndInTime ??
              obj.inTime ??
              obj.clockInHistory?.checkTime
          );
          const outRaw = toLocalTimeHms(
            obj.endWorkTime ??
              obj.clockOutTime ??
              obj.workOutTime ??
              obj.attndOutTime ??
              obj.outTime ??
              obj.clockOutHistory?.checkTime
          );
          const timeRe = /\b([01]\d|2[0-3]):[0-5]\d\b/;
          const clockIn = typeof inRaw === 'string' && timeRe.test(inRaw) ? inRaw.match(timeRe)[0] : null;
          const clockOut = typeof outRaw === 'string' && timeRe.test(outRaw) ? outRaw.match(timeRe)[0] : null;

          let workedMinutes = 0;
          const durationCandidates = [
            obj.dailyWorkHoursDto?.sumWorkingHours,
            obj.sumWorkingHours,
            obj.workingTime?.totalStr,
            obj.workingTime?.total,
            obj.totalWorkingHours,
            obj.recognizedWorkingHours,
            obj.workTime,
            obj.workingHours
          ];
          for (const dc of durationCandidates) {
            const mins = parseDurationToMinutes(dc);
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
            .join(' ');
          const parsedLabels = detectLeaveOrHolidayFromLabel(statusText);
          const isHoliday = Boolean(obj.holiDay === true || obj.holiday === true || obj.isHoliday === true || parsedLabels.isHoliday);

          if (clockIn || clockOut || workedMinutes > 0 || isHoliday || parsedLabels.leaveLabel) {
            foundDatesInEntry.add(isoDate);
            upsertDay(isoDate, {
              clockIn,
              clockOut,
              workedMinutes,
              isHoliday,
              holidayName: typeof obj.holidayName === 'string' && obj.holidayName.trim() ? obj.holidayName.trim() : parsedLabels.holidayName,
              leaveLabel: parsedLabels.leaveLabel,
              statusLabel: clean(statusText) || null
            });
          }
        }

        for (const k of Object.keys(obj)) {
          if (typeof obj[k] === 'object') visit(obj[k]);
        }
      };

      try {
        visit(entry.data);
      } catch {}

      if (foundDatesInEntry.size >= 3 && foundDatesInEntry.size > bestApiCount && entry.url) {
        bestApiCount = foundDatesInEntry.size;
        discoveredMonthlyApiUrl = entry.url;
      }
    }

    // 2. DOM table / calendar / accordion extraction on /ehr/app/attend/my-attendance-status
    const bodyText = clean(document.body?.innerText || '').slice(0, 800);
    const headerMonthMatch = bodyText.match(/(20\d{2})\s*[.-]\s*(\d{1,2})/) || bodyText.match(/(20\d{2})년\s*(\d{1,2})월/);
    const domMatchesMonth =
      !headerMonthMatch ||
      `${headerMonthMatch[1]}-${pad2(parseInt(headerMonthMatch[2], 10))}` === ym;

    if (domMatchesMonth) {
      const rows = Array.from(
        document.querySelectorAll('tr, .tb_row, .timeline_row, [class*="attend_row"], [class*="week_row"], [class*="day_row"], li')
      );
      for (const row of rows) {
        const rowTxt = clean(row.innerText);
        if (!rowTxt || rowTxt.length > 350) continue;

        const dateMatch =
          rowTxt.match(/\b(20\d{2}[-./]\d{1,2}[-./]\d{1,2})\b/) ||
          rowTxt.match(/\b(\d{1,2}\.\d{1,2})\s*\([월화수목금토일]\)/) ||
          rowTxt.match(/^(\d{1,2}\s*\([월화수목금토일]\))/) ||
          rowTxt.match(/^(\d{1,2})일?\s*[(\s]?[월화수목금토일][)\s]?/);
        if (!dateMatch) continue;

        let isoDate = normalizeIsoDate(dateMatch[1], ym);
        if (!isoDate && /^\d{1,2}$/.test(dateMatch[1])) {
          const dn = parseInt(dateMatch[1], 10);
          if (dn >= 1 && dn <= 31) isoDate = `${ym}-${pad2(dn)}`;
        }
        if (!isoDate || !isoDate.startsWith(ym)) continue;

        const times = rowTxt.match(/\b([01]\d|2[0-3]):[0-5]\d(?::[0-5]\d)?\b/g) || [];
        const durMatch =
          rowTxt.match(/(\d+)\s*h\s*(\d+)\s*m/i) ||
          rowTxt.match(/(\d+)\s*시간\s*(\d+)\s*분/);
        const workedMinutes = durMatch ? parseInt(durMatch[1], 10) * 60 + parseInt(durMatch[2], 10) : 0;
        const parsedLabels = detectLeaveOrHolidayFromLabel(rowTxt);

        if (times.length > 0 || workedMinutes > 0 || parsedLabels.isHoliday || parsedLabels.leaveLabel) {
          upsertDay(isoDate, {
            clockIn: times[0] ? times[0].slice(0, 5) : null,
            clockOut: times.length >= 2 ? times[1].slice(0, 5) : null,
            workedMinutes,
            isHoliday: parsedLabels.isHoliday,
            holidayName: parsedLabels.holidayName,
            leaveLabel: parsedLabels.leaveLabel
          });
        }
      }
    }

    return {
      yearMonth: ym,
      days: Array.from(dayMap.values()).sort((a, b) => a.date.localeCompare(b.date)),
      discoveredMonthlyApiUrl
    };
  };

  const fetchSameOriginJson = async (url, extraHeaders = {}) => {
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
        return { ok: false, status: res.status, data: null };
      }
      const ct = (res.headers.get('content-type') || '').toLowerCase();
      if (!ct.includes('json')) return { ok: false, status: res.status, data: null };
      return { ok: true, status: res.status, data: await res.json() };
    } catch (err) {
      return { ok: false, status: 0, data: null, error: String(err?.message || err) };
    }
  };

  const rewriteMonthInUrl = (rawUrl, ym, fromDate, toDate) => {
    try {
      const u = new URL(rawUrl, location.origin);
      const compactYm = ym.replace('-', '');
      const [yStr, mStr] = ym.split('-');
      let changed = false;
      for (const [k, v] of u.searchParams.entries()) {
        const kl = k.toLowerCase();
        if (/^\d{4}-\d{2}-\d{2}$/.test(v)) {
          u.searchParams.set(k, kl.includes('end') || kl.includes('to') ? toDate : fromDate);
          changed = true;
        } else if (/^\d{4}-\d{2}$/.test(v)) {
          u.searchParams.set(k, ym);
          changed = true;
        } else if (/^\d{6}$/.test(v) && (v.startsWith('202') || v.startsWith('203'))) {
          u.searchParams.set(k, compactYm);
          changed = true;
        } else if (kl === 'year' && /^\d{4}$/.test(v)) {
          u.searchParams.set(k, yStr);
          changed = true;
        } else if (kl === 'month' && /^\d{1,2}$/.test(v)) {
          u.searchParams.set(k, String(parseInt(mStr, 10)));
          changed = true;
        }
      }
      if (!changed && /\/20\d{2}-\d{2}(-\d{2})?/.test(u.pathname)) {
        u.pathname = u.pathname.replace(/\/20\d{2}-\d{2}(-\d{2})?/, `/${fromDate}`);
      }
      return u.toString();
    } catch {
      return rawUrl;
    }
  };

  const extractDaysFromAnyJsonInPage = (json, ym, upsertFn) => {
    let found = 0;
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
        obj.workingDay ??
        obj.date ??
        obj.day;

      const isoDate = normalizeIsoDate(String(rawDate || ''), ym);
      if (isoDate && isoDate.startsWith(ym)) {
        const inRaw = toLocalTimeHms(
          obj.startWorkTime ??
            obj.clockInTime ??
            obj.workInTime ??
            obj.attndInTime ??
            obj.inTime ??
            obj.clockInHistory?.checkTime
        );
        const outRaw = toLocalTimeHms(
          obj.endWorkTime ??
            obj.clockOutTime ??
            obj.workOutTime ??
            obj.attndOutTime ??
            obj.outTime ??
            obj.clockOutHistory?.checkTime
        );
        const timeRe = /\b([01]\d|2[0-3]):[0-5]\d\b/;
        const clockIn = typeof inRaw === 'string' && timeRe.test(inRaw) ? inRaw.match(timeRe)[0] : null;
        const clockOut = typeof outRaw === 'string' && timeRe.test(outRaw) ? outRaw.match(timeRe)[0] : null;

        let workedMinutes = 0;
        const durationCandidates = [
          obj.dailyWorkHoursDto?.sumWorkingHours,
          obj.sumWorkingHours,
          obj.workingTime?.totalStr,
          obj.workingTime?.total,
          obj.totalWorkingHours,
          obj.recognizedWorkingHours,
          obj.basicWorkingHours,
          obj.workTime,
          obj.workingHours,
          obj.totalWorkTime
        ];
        for (const dc of durationCandidates) {
          const mins = parseDurationToMinutes(dc);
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
          obj.statusName,
          obj.dayTypeName
        ]
          .filter((v) => typeof v === 'string' && v.trim())
          .join(' ');
        const isHoliday = Boolean(
          obj.holiDay === true ||
            obj.holiday === true ||
            obj.isHoliday === true ||
            /(놀금|지정\s*휴일|공휴일|대체공휴일|임시공휴일|창립기념일|전사\s*휴무|회사\s*휴무|휴일|휴무)/.test(statusText)
        );
        const leaveLabel = /(반반차|오전반차|오후반차|반차|연차|월차|휴가|병가|경조|포상휴가|대체휴가)/.test(statusText)
          ? clean(statusText)
          : null;

        if (clockIn || clockOut || workedMinutes > 0 || isHoliday || leaveLabel) {
          found++;
          upsertFn(isoDate, {
            clockIn,
            clockOut,
            workedMinutes,
            isHoliday,
            holidayName: typeof obj.holidayName === 'string' && obj.holidayName.trim() ? obj.holidayName.trim() : null,
            leaveLabel,
            statusLabel: clean(statusText) || null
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
    return found;
  };

  const parseDopCalendarMonthData = (calData, ym, upsertFn, calEventsOut) => {
    const list = calData?.data?.dayInfoList || calData?.dayInfoList;
    if (!Array.isArray(list) || list.length === 0) return 0;

    let count = 0;
    for (const item of list) {
      if (!item || typeof item !== 'object') continue;
      const isoDate = normalizeIsoDate(String(item.accrualDate || ''), ym);
      if (!isoDate || !isoDate.startsWith(ym)) continue;

      const wi = item.workInfo || {};
      const inHms = toLocalTimeHms(wi.startWorkTime);
      const outHms = toLocalTimeHms(wi.endWorkTime);
      const timeRe = /\b([01]\d|2[0-3]):[0-5]\d\b/;
      const clockIn = typeof inHms === 'string' && timeRe.test(inHms) ? inHms.match(timeRe)[0] : null;
      const clockOut = typeof outHms === 'string' && timeRe.test(outHms) ? outHms.match(timeRe)[0] : null;

      // workInfo.sumWorkingHours is exact seconds (e.g. 31801 = 8h 50m 1s)
      const workedSeconds = typeof wi.sumWorkingHours === 'number' && wi.sumWorkingHours > 0 ? wi.sumWorkingHours : 0;
      const unApprovedOtSec =
        typeof wi.unApprovedOvertimeWorkingHours === 'number' && wi.unApprovedOvertimeWorkingHours > 0
          ? wi.unApprovedOvertimeWorkingHours
          : 0;
      const workedMinutes = Math.round((workedSeconds / 60) * 10) / 10;
      const unApprovedOvertimeMinutes = Math.round((unApprovedOtSec / 60) * 10) / 10;

      // Exact leave hours from leaveList (e.g. 14400 = 4h 반차, 28800 = 8h 연차)
      const leaves = Array.isArray(item.leaveList) ? item.leaveList : [];
      let leaveSeconds = 0;
      const leaveTitles = [];
      for (const lv of leaves) {
        if (!lv || typeof lv !== 'object') continue;
        const sec = typeof lv.leaveHours === 'number' ? lv.leaveHours : 0;
        leaveSeconds += sec;
        const t = clean(lv.title || lv.leaveName || lv.name || '휴가');
        const hrs = sec > 0 ? Math.round((sec / 3600) * 10) / 10 : 0;
        const labeled = hrs > 0 && hrs < 8 ? `${t}(${hrs}h)` : t;
        if (labeled) leaveTitles.push(labeled);
        if (calEventsOut) {
          calEventsOut.push({
            date: isoDate,
            title: labeled || '휴가',
            eventType: 'leave',
            calendarName: '다우오피스 근태',
            calendarScope: 'personal',
            allDay: sec >= 28800
          });
        }
      }
      const leaveMinutes = Math.round((leaveSeconds / 60) * 10) / 10;

      // Holidays & Company designated holidays (놀금 / 공휴일 / 유급휴일 등)
      const holidays = Array.isArray(item.holidayList) ? item.holidayList : [];
      const holTitles = [];
      for (const h of holidays) {
        const hTitle =
          typeof h === 'string'
            ? clean(h)
            : clean(h?.title || h?.holidayName || h?.name || h?.summary || h?.description || '');
        if (hTitle) {
          holTitles.push(hTitle);
          if (calEventsOut) {
            const isComp = /(놀금|지정|창립|전사|회사|사내|패밀리|리프레시|휴무)/.test(hTitle);
            calEventsOut.push({
              date: isoDate,
              title: hTitle,
              eventType: 'holiday',
              calendarName: isComp ? '사내 지정휴일' : '다우오피스 휴일',
              calendarScope: isComp ? 'company' : 'holiday',
              allDay: true
            });
          }
        }
      }

      const dayType = String(item.dayType || '').toUpperCase();
      const dt = new Date(`${isoDate}T00:00:00+09:00`);
      const dow = dt.getDay();
      const isWeekend = dow === 0 || dow === 6;
      const isNonWorkingDayType =
        dayType !== '' &&
        dayType !== 'WORKING_DAY' &&
        dayType !== 'WORK_DAY' &&
        !isWeekend;

      const isHoliday = holTitles.length > 0 || isNonWorkingDayType;
      const holidayName =
        holTitles.length > 0
          ? holTitles.join(', ')
          : isNonWorkingDayType
            ? (dayType.includes('PAID') || dayType.includes('COMPANY') ? '지정휴일(놀금)' : '휴일')
            : null;

      if (isHoliday && holTitles.length === 0 && calEventsOut && holidayName) {
        calEventsOut.push({
          date: isoDate,
          title: holidayName,
          eventType: 'holiday',
          calendarName: '다우오피스 근태 캘린더',
          calendarScope: holidayName.includes('지정') || holidayName.includes('놀금') ? 'company' : 'holiday',
          allDay: true
        });
      }

      upsertFn(isoDate, {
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
      count++;
    }
    return count;
  };

  const fetchDashboardInPageContext = async (requestedYearMonth) => {
    const now = new Date();
    const ym =
      requestedYearMonth && /^\d{4}-\d{2}$/.test(requestedYearMonth)
        ? requestedYearMonth
        : `${now.getFullYear()}-${pad2(now.getMonth() + 1)}`;
    const [yStr, mStr] = ym.split('-');
    const lastDay = new Date(parseInt(yStr, 10), parseInt(mStr, 10), 0).getDate();
    const fromDate = `${ym}-01`;
    const toDate = `${ym}-${pad2(lastDay)}`;

    const debug = {
      ym,
      pageUrl: location.href,
      probedUrls: []
    };

    const dayMap = new Map();
    const dopCalendarEvents = [];
    let dopRecordSummary = null;

    const upsertDay = (date, patch) => {
      if (!date || !date.startsWith(ym)) return;
      const cur = dayMap.get(date) || {
        date,
        clockIn: null,
        clockOut: null,
        workedMinutes: 0,
        unApprovedOvertimeMinutes: 0,
        leaveMinutes: 0,
        isHoliday: false,
        holidayName: null,
        leaveLabel: null,
        statusLabel: null,
        dayType: null
      };
      if (patch.clockIn && !cur.clockIn) cur.clockIn = patch.clockIn;
      if (patch.clockOut && !cur.clockOut) cur.clockOut = patch.clockOut;
      if (typeof patch.workedMinutes === 'number' && patch.workedMinutes > cur.workedMinutes) {
        cur.workedMinutes = patch.workedMinutes;
      }
      if (typeof patch.unApprovedOvertimeMinutes === 'number' && patch.unApprovedOvertimeMinutes > cur.unApprovedOvertimeMinutes) {
        cur.unApprovedOvertimeMinutes = patch.unApprovedOvertimeMinutes;
      }
      if (typeof patch.leaveMinutes === 'number' && patch.leaveMinutes > cur.leaveMinutes) {
        cur.leaveMinutes = patch.leaveMinutes;
      }
      if (patch.isHoliday) cur.isHoliday = true;
      if (patch.holidayName && !cur.holidayName) cur.holidayName = patch.holidayName;
      if (patch.leaveLabel && !cur.leaveLabel) cur.leaveLabel = patch.leaveLabel;
      if (patch.statusLabel && !cur.statusLabel) cur.statusLabel = patch.statusLabel;
      if (patch.dayType && !cur.dayType) cur.dayType = patch.dayType;
      dayMap.set(date, cur);
    };

    // 1. Primary: DaouOffice 4.0 (DOP) Monthly Work Calendar & Monthly User Record!
    const dopCalUrl = `/api/attend/normal/work/calendar/monthly?accrualDate=${encodeURIComponent(fromDate)}`;
    const dopRecUrl = `/api/attend/normal/work/user/record/monthly?accrualDate=${encodeURIComponent(fromDate)}`;

    let [dopCalRes, dopRecRes] = await Promise.all([
      fetchSameOriginJson(dopCalUrl, { timezoneoffset: '540' }),
      fetchSameOriginJson(dopRecUrl, { timezoneoffset: '540' })
    ]);

    debug.probedUrls.push({ url: dopCalUrl, status: dopCalRes.status, ok: dopCalRes.ok });
    debug.probedUrls.push({ url: dopRecUrl, status: dopRecRes.status, ok: dopRecRes.ok });

    const authExpired = dopCalRes.status === 401 || dopCalRes.status === 403 || dopRecRes.status === 401;

    let dopDayCount = 0;
    if (dopCalRes.ok && dopCalRes.data) {
      dopDayCount = parseDopCalendarMonthData(dopCalRes.data, ym, upsertDay, dopCalendarEvents);
    }

    // If start-of-month accrualDate returned 0 days (e.g. work group started mid/end of month), retry with end-of-month!
    if (!authExpired && dopDayCount === 0 && toDate !== fromDate) {
      const dopCalEndUrl = `/api/attend/normal/work/calendar/monthly?accrualDate=${encodeURIComponent(toDate)}`;
      const dopRecEndUrl = `/api/attend/normal/work/user/record/monthly?accrualDate=${encodeURIComponent(toDate)}`;
      const [calEndRes, recEndRes] = await Promise.all([
        fetchSameOriginJson(dopCalEndUrl, { timezoneoffset: '540' }),
        fetchSameOriginJson(dopRecEndUrl, { timezoneoffset: '540' })
      ]);
      debug.probedUrls.push({ url: dopCalEndUrl, status: calEndRes.status, ok: calEndRes.ok });
      debug.probedUrls.push({ url: dopRecEndUrl, status: recEndRes.status, ok: recEndRes.ok });
      if (calEndRes.ok && calEndRes.data) {
        dopDayCount = parseDopCalendarMonthData(calEndRes.data, ym, upsertDay, dopCalendarEvents);
      }
      if (recEndRes.ok && recEndRes.data?.data && (!dopRecRes.ok || !dopRecRes.data?.data)) {
        dopRecRes = recEndRes;
      }
    }

    if (dopRecRes.ok && dopRecRes.data?.data) {
      const rd = dopRecRes.data.data;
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

    // 2. Fallback: Classic DaouOffice /api/user/session + /api/ehr/timeline/month + /api/calendar/* (only if DOP didn't return data)
    let userId = null;
    let userName = null;
    let rawCalendars = [];
    let rawEvents = [];

    if (dopDayCount === 0) {
      const baseExtract = extractMonthlyDataFromPage(ym);
      for (const d of baseExtract.days) upsertDay(d.date, d);

      const sessRes = await fetchSameOriginJson('/api/user/session');
      if (sessRes.ok && sessRes.data?.data?.id) {
        userId = sessRes.data.data.id;
        userName = sessRes.data.data.name || null;

        const timelineUrl = `/api/ehr/timeline/month?baseDate=${encodeURIComponent(fromDate)}&userId=${encodeURIComponent(String(userId))}`;
        const tlRes = await fetchSameOriginJson(timelineUrl, { timezoneoffset: '540' });
        if (tlRes.ok && tlRes.data) {
          extractDaysFromAnyJsonInPage(tlRes.data, ym, upsertDay);
        }

        const c1 = await fetchSameOriginJson(`/api/calendar/user/${userId}/calendar`);
        if (c1.ok && Array.isArray(c1.data?.data)) rawCalendars = c1.data.data;

        const calIds = rawCalendars.filter((c) => c && typeof c.id === 'number').map((c) => String(c.id));
        if (calIds.length > 0) {
          const params = new URLSearchParams();
          params.set('timeMin', `${fromDate}T00:00:00.000+09:00`);
          params.set('timeMax', `${toDate}T23:59:59.999+09:00`);
          for (const id of calIds) params.append('calendarIds[]', id);
          const evRes = await fetchSameOriginJson(`/api/calendar/event?${params.toString()}`);
          if (evRes.ok && Array.isArray(evRes.data?.data)) rawEvents.push(...evRes.data.data);
        }
      }
    }

    return {
      yearMonth: ym,
      authExpired,
      userId,
      userName,
      attendanceSource: dopDayCount > 0 ? 'dop-work-calendar-api' : dayMap.size > 0 ? 'tab-extract' : 'none',
      calendarSource: dopDayCount > 0 ? 'dop-work-calendar-api' : rawEvents.length > 0 ? 'daou-calendar-api' : 'none',
      days: Array.from(dayMap.values()).sort((a, b) => a.date.localeCompare(b.date)),
      dopCalendarEvents,
      dopRecordSummary,
      rawCalendars,
      rawEvents,
      discoveredMonthlyApiUrl: dopDayCount > 0 ? dopCalUrl : null,
      debug
    };
  };

  const onPageReady = () => {
    if (document.body) {
      const obs = new MutationObserver(() => scheduleProbe(500));
      obs.observe(document.body, { childList: true, subtree: true, characterData: true });
    }
    scheduleProbe(700);
    setTimeout(() => {
      tryAutoLoginAsync(false);
    }, 350);
    setTimeout(() => {
      tryAutoLoginAsync(false);
    }, 1200);
  };

  if (document.readyState === 'loading') {
    window.addEventListener('DOMContentLoaded', onPageReady);
  } else {
    onPageReady();
  }
})();

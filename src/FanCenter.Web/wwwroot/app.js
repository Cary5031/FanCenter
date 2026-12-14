'use strict';

// FanCenter 狀態網頁：唯讀。資料來自 /api/status（每 2 秒）與 /api/history（趨勢圖）。
(() => {
  const $ = (sel, el = document) => el.querySelector(sel);
  const ESC = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };
  const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ESC[c]);
  const SVGNS = 'http://www.w3.org/2000/svg';

  const MODE = { Auto: '自動', Manual: '手動', Curve: '曲線', Smart: '智慧' };
  const PROFILE = { Quiet: '靜音', Balanced: '平衡', Performance: '效能' };
  const LIMIT_MODE = { Unmanaged: '不管理', Manual: '固定上限', Smart: '智慧調節' };
  const KIND = { Cpu: '處理器', Gpu: '顯示晶片', Motherboard: '主機板', Laptop: '筆電', Memory: '記憶體', Storage: '儲存裝置', Cooler: '散熱器', Psu: '電源', Battery: '電池', Network: '網路', Other: '其他' };
  const ROLE = {
    CpuTemperature: 'CPU 溫度', CpuPower: 'CPU 功耗', CpuLoad: 'CPU 負載', GpuCoreTemperature: 'GPU 核心', GpuHotSpotTemperature: 'GPU 熱點',
    GpuMemoryTemperature: '顯示記憶體', GpuPower: 'GPU 功耗', GpuLoad: 'GPU 負載', GpuMemoryControllerLoad: '記憶體控制器', GpuThrottleReasons: '降頻原因',
    SystemTemperature: '系統溫度', StorageTemperature: '儲存裝置', GpuPowerState: '電源狀態', MemoryModuleTemperature: '記憶體模組',
  };
  const SEVERITY = { Critical: ['critical', '■', '嚴重'], Warning: ['warning', '▲', '警告'], Info: ['neutral', '●', '訊息'] };
  const RANGE_TEXT = { 600: '10 分鐘', 1800: '30 分鐘', 21600: '6 小時', 86400: '24 小時' };

  const fmtTime = new Intl.DateTimeFormat('zh-TW', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
  const fmtTimeSec = new Intl.DateTimeFormat('zh-TW', { hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' });
  const fmtDateTime = new Intl.DateTimeFormat('zh-TW', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });

  const savedRange = Number(localStorage.getItem('fcw-range'));
  const state = {
    status: null,
    history: null,
    error: null,
    range: RANGE_TEXT[savedRange] ? savedRange : 1800,
    specs: [],
    specKey: '',
    layoutKey: '',
    frames: new Map(),
    open: new Set(safeJson(localStorage.getItem('fcw-open'), [])),
    filter: '',
    cells: new Map(),
    statusTimer: 0,
    historyTimer: 0,
    active: false,
  };

  class AuthError extends Error {}

  function safeJson(text, fallback) {
    try {
      return JSON.parse(text) ?? fallback;
    } catch {
      return fallback;
    }
  }

  // ───────── 數字與時間 ─────────
  function digits(unit, v) {
    const a = Math.abs(v);
    if (unit === 'V') return 3;
    if (unit === 'A') return 2;
    if (unit === '°C') return 1;
    if (unit === 'MHz' || unit === 'RPM' || unit === '次' || unit === '小時') return 0;
    if (unit === '%') return a >= 100 ? 0 : 1;
    return a >= 100 ? 0 : a >= 10 ? 1 : 2;
  }

  function num(v, unit) {
    if (v == null || !Number.isFinite(v)) return '—';
    const d = digits(unit, v);
    return v.toLocaleString('zh-TW', { minimumFractionDigits: d, maximumFractionDigits: d });
  }

  function val(v, unit) {
    if (v == null || !Number.isFinite(v)) return '—';
    const tight = unit === '%' || unit === '°C';
    return num(v, unit) + (unit ? (tight ? '' : ' ') + unit : '');
  }

  function duration(ms) {
    const s = Math.max(0, ms / 1000);
    if (s < 60) return `${Math.round(s)} 秒`;
    const m = Math.floor(s / 60);
    if (m < 60) return `${m} 分鐘`;
    const h = Math.floor(m / 60);
    if (h < 48) return `${h} 小時 ${m % 60} 分`;
    return `${Math.floor(h / 24)} 天 ${h % 24} 小時`;
  }

  const ms = iso => (iso ? Date.parse(iso) : NaN);

  // 風扇轉速表、需求是整數百分比，不顯示小數
  const pct = v => (v == null || !Number.isFinite(v) ? '—' : `${Math.round(v)}%`);
  const specVal = (v, spec) => (spec.int ? pct(v) : val(v, spec.unit));

  // 線尾標籤超出右側邊界時截斷（用畫布量 12px 文字的實際寬度）
  let measureCtx = null;
  function textWidth(text) {
    if (!measureCtx) {
      measureCtx = document.createElement('canvas').getContext('2d');
      measureCtx.font = `12px ${getComputedStyle(document.body).fontFamily}`;
    }

    return measureCtx.measureText(text).width;
  }

  function fitText(text, maxWidth) {
    if (textWidth(text) <= maxWidth) return text;
    const chars = [...text];
    while (chars.length > 1 && textWidth(`${chars.join('')}…`) > maxWidth) chars.pop();
    return `${chars.join('').trimEnd()}…`;
  }

  // ───────── API ─────────
  async function api(path, init) {
    const res = await fetch(path, { credentials: 'same-origin', cache: 'no-store', ...init });
    if (res.status === 401) throw new AuthError('需要登入');
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    return res.status === 204 ? null : res.json();
  }

  // ───────── 登入 ─────────
  function showLogin() {
    state.active = false;
    clearTimeout(state.statusTimer);
    clearTimeout(state.historyTimer);
    $('#app').hidden = true;
    $('#login').hidden = false;
    $('#key').focus();
  }

  function start() {
    state.active = true;
    $('#login').hidden = true;
    $('#app').hidden = false;
    loadStatus();
  }

  $('#login-form').addEventListener('submit', async e => {
    e.preventDefault();
    const button = $('#login-button');
    const error = $('#login-error');
    button.disabled = true;
    error.textContent = '';
    try {
      const res = await fetch('/api/login', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ key: $('#key').value }),
        credentials: 'same-origin',
      });
      if (res.status === 204) {
        start();
        return;
      }

      const body = await res.json().catch(() => ({}));
      error.textContent = body.error || `登入失敗（HTTP ${res.status}）`;
    } catch {
      error.textContent = '連不上伺服器，請稍後再試';
    } finally {
      button.disabled = false;
    }
  });

  $('#logout').addEventListener('click', async () => {
    try {
      await fetch('/api/logout', { method: 'POST', credentials: 'same-origin' });
    } finally {
      $('#key').value = '';
      showLogin();
    }
  });

  // ───────── 定期更新（分頁在背景時暫停） ─────────
  async function loadStatus() {
    clearTimeout(state.statusTimer);
    if (!state.active || document.hidden) return;
    try {
      state.status = await api('/api/status');
      state.error = null;
      render();
    } catch (e) {
      if (e instanceof AuthError) {
        showLogin();
        return;
      }

      state.error = { message: e.message || String(e), since: state.error?.since ?? Date.now() };
      renderTop();
    }

    const seconds = state.status?.web?.pollSeconds ?? 2;
    state.statusTimer = setTimeout(loadStatus, Math.max(2000, seconds * 1000));
  }

  function historyInterval() {
    return state.range <= 600 ? 5000 : state.range <= 1800 ? 15000 : state.range <= 21600 ? 60000 : 120000;
  }

  async function loadHistory() {
    clearTimeout(state.historyTimer);
    if (!state.active || document.hidden) return;
    const ids = [...new Set(state.specs.flatMap(sp => [...sp.series, ...sp.refs].map(s => s.id)))];
    if (ids.length) {
      for (const frame of state.frames.values()) frame.root.classList.add('loading');
      try {
        state.history = await api(`/api/history?seconds=${state.range}&ids=${encodeURIComponent(ids.join(','))}`);
        drawCharts();
      } catch (e) {
        if (e instanceof AuthError) {
          showLogin();
          return;
        }
      } finally {
        for (const frame of state.frames.values()) frame.root.classList.remove('loading');
      }
    }

    state.historyTimer = setTimeout(loadHistory, historyInterval());
  }

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && state.active) {
      loadStatus();
      loadHistory();
    }
  });

  // ───────── 資料整理 ─────────
  function flatten(report) {
    return (report?.devices ?? []).flatMap(d => d.sensors.map(s => ({ ...s, device: d })));
  }

  function shortGpu(name) {
    return name.replace(/\((TM|R)\)/gi, '').replace(/^(AMD|NVIDIA|Intel\(R\)|Intel)\s+/i, '').replace(/\s+Graphics$/i, '').replace(/^GeForce\s+/i, '').replace(/\s+/g, ' ').trim();
  }

  function shortDisk(name) {
    const words = name.split(/\s+/);
    return words.length > 1 ? `${words[0]} ${words[1].slice(0, 10)}` : name.slice(0, 18);
  }

  function currentValue(id, report, flat) {
    if (id.startsWith('fan:')) {
      const f = report.devices.flatMap(d => d.fans).find(x => x.id === id.slice(4));
      return f ? (f.dutyPercent ?? f.commandedPercent ?? null) : null;
    }

    if (id.startsWith('limit:')) {
      return report.devices.flatMap(d => d.powerLimits).find(x => x.id === id.slice(6))?.limitWatts ?? null;
    }

    return flat.find(s => s.id === id)?.value ?? null;
  }

  function chartSpecs(report, flat) {
    const specs = [];
    const gpus = report.devices.filter(d => d.kind === 'Gpu');
    const firstRole = (role, kind) =>
      flat.find(s => s.role === role && (!kind || s.device.kind === kind)) ?? (kind ? flat.find(s => s.role === role) : undefined);

    const chip = [];
    const cpu = firstRole('CpuTemperature', 'Cpu');
    if (cpu) chip.push({ id: cpu.id, name: 'CPU' });
    for (const d of gpus) {
      const t = d.sensors.find(s => s.role === 'GpuHotSpotTemperature') ?? d.sensors.find(s => s.role === 'GpuCoreTemperature');
      if (t) chip.push({ id: t.id, name: shortGpu(d.name) });
    }

    const board = firstRole('SystemTemperature');
    if (board) chip.push({ id: board.id, name: '主機板' });
    if (chip.length) specs.push({ key: 'chip', title: '處理器・顯示晶片溫度', unit: '°C', series: chip.slice(0, 8), refs: [] });

    const mem = [
      ...flat.filter(s => s.role === 'MemoryModuleTemperature').map(s => ({ id: s.id, name: s.name })),
      ...flat.filter(s => s.role === 'StorageTemperature').map(s => ({ id: s.id, name: `SSD ${shortDisk(s.device.name)}` })),
    ];
    if (mem.length) specs.push({ key: 'mem', title: '記憶體模組・SSD 溫度', unit: '°C', series: mem.slice(0, 8), refs: [] });

    const fans = report.devices.flatMap(d => d.fans.map(f => ({ id: `fan:${f.id}`, name: f.name })));
    if (fans.length) specs.push({ key: 'fans', title: '風扇轉速', unit: '%', int: true, fixed: [0, 100], series: fans.slice(0, 8), refs: [] });

    const power = [];
    const cpuPower = firstRole('CpuPower');
    if (cpuPower) power.push({ id: cpuPower.id, name: 'CPU 封裝' });
    for (const d of gpus) {
      const p = d.sensors.find(s => s.kind === 'Power' && /ASIC|Board|板卡/i.test(s.name)) ?? d.sensors.find(s => s.role === 'GpuPower');
      if (p) power.push({ id: p.id, name: shortGpu(d.name) });
    }

    const refs = report.devices.flatMap(d => d.powerLimits.map(p => ({ id: `limit:${p.id}`, name: d.kind === 'Cpu' ? 'CPU 上限' : `${shortGpu(d.name)} 上限` })));
    if (power.length) specs.push({ key: 'power', title: '功耗', unit: 'W', zero: true, series: power.slice(0, 8), refs: refs.slice(0, 3) });

    const load = [];
    const cpuLoad = firstRole('CpuLoad');
    if (cpuLoad) load.push({ id: cpuLoad.id, name: 'CPU' });
    for (const d of gpus) {
      const l = d.sensors.find(s => s.role === 'GpuLoad');
      if (l) load.push({ id: l.id, name: shortGpu(d.name) });
    }

    const sysMem = flat.find(s => s.device.kind === 'Memory' && s.kind === 'Load');
    if (sysMem) load.push({ id: sysMem.id, name: '系統記憶體' });
    if (load.length) specs.push({ key: 'load', title: '負載・記憶體用量', unit: '%', fixed: [0, 100], series: load.slice(0, 8), refs: [] });

    for (const spec of specs) spec.series.forEach((s, i) => { s.color = `var(--s${i + 1})`; });
    return specs;
  }

  // ───────── 畫面 ─────────
  function render() {
    const report = state.status.report;
    const flat = flatten(report);
    renderTop();
    renderAlerts(report);
    renderTiles(report, flat);
    renderFans(report);
    renderPower(report);

    const specs = report ? chartSpecs(report, flat) : [];
    const key = JSON.stringify(specs.map(sp => [sp.key, sp.series.map(s => s.id), sp.refs.map(r => r.id)]));
    state.specs = specs;
    if (key !== state.specKey) {
      state.specKey = key;
      buildChartFrames();
      loadHistory();
    }

    updateLegends(report, flat);
    renderSensors(report, flat);
    $('#footer').textContent = `FanCenter 狀態網頁 ${state.status.web.version} · 只讀取狀態，不能變更任何設定`;
  }

  function hostState() {
    if (state.error) return ['critical', '■', '連不上狀態網頁'];
    const s = state.status;
    if (!s) return ['neutral', '●', '載入中'];
    const fc = s.fanCenter;
    if (fc.state === 'unreachable') return ['critical', '■', 'FanCenter 未回應'];
    if (fc.state === 'waiting') return ['neutral', '●', '等待資料'];
    if (fc.state === 'starting') return ['neutral', '●', 'FanCenter 啟動中'];
    if (fc.state === 'stalled') return ['serious', '◆', '資料停止更新'];
    const alerts = s.report?.alerts ?? [];
    const critical = alerts.filter(a => a.severity === 'Critical').length;
    const warning = alerts.filter(a => a.severity === 'Warning').length;
    if (critical) return ['critical', '■', `嚴重警示 ${critical} 項`];
    if (warning) return ['warning', '▲', `警示 ${warning} 項`];
    return ['good', '●', '正常'];
  }

  function renderTop() {
    const [tone, icon, text] = hostState();
    const chip = $('#host-state');
    chip.className = `state tone-${tone}`;
    chip.innerHTML = `<span class="icon" aria-hidden="true">${icon}</span>${esc(text)}`;

    const s = state.status;
    const banner = $('#banner');
    if (!s) {
      banner.hidden = true;
      return;
    }

    const report = s.report;
    $('#title').textContent = s.web.title;
    document.title = `${s.web.title} · FanCenter 狀態`;
    const board = report?.devices.find(d => d.kind === 'Motherboard' || d.kind === 'Laptop');
    const cpu = report?.devices.find(d => d.kind === 'Cpu');
    $('#subtitle').textContent = [board?.name, cpu?.name].filter(Boolean).join(' · ');

    const now = ms(s.web.nowUtc);
    const parts = [];
    const reportTime = ms(s.fanCenter.reportTimeUtc);
    if (Number.isFinite(reportTime)) parts.push(`資料時間 ${fmtTimeSec.format(reportTime)}（${duration(now - reportTime)}前）`);
    const boot = ms(s.web.bootUtc);
    parts.push(`開機 ${fmtDateTime.format(boot)}（已運作 ${duration(now - boot)}）`);
    if (report?.app) parts.push(`FanCenter ${report.app.version.split('+')[0]}，已執行 ${duration(now - ms(report.app.startedUtc))}`);
    $('#meta').innerHTML = parts.map(p => `<span>${esc(p)}</span>`).join('');

    let message = null;
    let critical = true;
    if (state.error) {
      message = `連不上狀態網頁服務（${esc(state.error.message)}，${fmtTime.format(state.error.since)} 起）。下方是最後一次取得的資料。`;
    } else if (s.fanCenter.state === 'unreachable') {
      const since = ms(s.fanCenter.errorSinceUtc);
      message = `讀不到 FanCenter：${esc(s.fanCenter.error)}（${fmtDateTime.format(since)} 起，已 ${duration(now - since)}）。`;
      if (report) message += ` 下方是 ${fmtDateTime.format(ms(s.fanCenter.lastOkUtc))} 的最後資料。`;
    } else if (s.fanCenter.state === 'stalled') {
      critical = false;
      message = `FanCenter 有回應，但控制引擎從 ${fmtTimeSec.format(reportTime)} 起沒有更新資料。`;
    }

    banner.hidden = !message;
    if (message) {
      banner.className = `banner tone-${critical ? 'critical' : 'serious'}`;
      banner.innerHTML = `<strong><span class="icon" aria-hidden="true">${critical ? '■' : '◆'}</span> ${message}</strong>`;
    }
  }

  function renderAlerts(report) {
    const alerts = report?.alerts ?? [];
    const box = $('#alerts');
    box.hidden = alerts.length === 0;
    box.innerHTML = alerts.map(a => {
      const [tone, icon, label] = SEVERITY[a.severity] ?? SEVERITY.Info;
      return `<div class="alert tone-${tone}"><strong><span class="icon" aria-hidden="true">${icon}</span> ${label}・${esc(a.title)}</strong><p>${esc(a.message)}</p></div>`;
    }).join('');
  }

  function tile(label, value, unit, sub) {
    return `<div class="tile"><div class="label">${esc(label)}</div>`
      + `<div class="value">${num(value, unit)}<span class="unit">${esc(unit)}</span></div>`
      + `<div class="sub">${esc(sub ?? '')}</div></div>`;
  }

  function renderTiles(report, flat) {
    if (!report) {
      $('#tiles').innerHTML = '';
      return;
    }

    const out = [];
    const withValue = flat.filter(s => s.value != null);
    const pick = (role, kind) => withValue.find(s => s.role === role && (!kind || s.device.kind === kind)) ?? withValue.find(s => s.role === role);
    const limits = report.devices.flatMap(d => d.powerLimits.map(p => ({ ...p, device: d })));

    const cpuT = pick('CpuTemperature', 'Cpu');
    if (cpuT) out.push(tile('CPU 溫度', cpuT.value, '°C', `FanCenter 啟動後最高 ${val(cpuT.max, '°C')}`));
    const cpuP = pick('CpuPower');
    if (cpuP) {
      const limit = limits.find(p => p.device.kind === 'Cpu');
      out.push(tile('CPU 功耗', cpuP.value, 'W', limit?.limitWatts != null ? `上限 ${val(limit.limitWatts, 'W')}（${LIMIT_MODE[limit.mode] ?? limit.mode}）` : `啟動後最高 ${val(cpuP.max, 'W')}`));
    }

    for (const d of report.devices.filter(x => x.kind === 'Gpu')) {
      const t = d.sensors.find(s => s.role === 'GpuHotSpotTemperature' && s.value != null) ?? d.sensors.find(s => s.role === 'GpuCoreTemperature' && s.value != null);
      if (!t) continue;
      const load = d.sensors.find(s => s.role === 'GpuLoad')?.value;
      const power = (d.sensors.find(s => s.kind === 'Power' && /ASIC|Board|板卡/i.test(s.name)) ?? d.sensors.find(s => s.role === 'GpuPower'))?.value;
      const sub = [load != null ? `負載 ${val(load, '%')}` : null, power != null ? `功耗 ${val(power, 'W')}` : null].filter(Boolean).join(' · ');
      out.push(tile(`${shortGpu(d.name)} 溫度`, t.value, '°C', sub));
    }

    const hottest = role => withValue.filter(s => s.role === role).sort((a, b) => b.value - a.value);
    const modules = hottest('MemoryModuleTemperature');
    if (modules.length) out.push(tile('記憶體模組溫度', modules[0].value, '°C', modules.length > 1 ? `${modules.length} 條中最高（${modules[0].name}）` : modules[0].name));
    const disks = hottest('StorageTemperature');
    if (disks.length) out.push(tile('SSD 溫度', disks[0].value, '°C', disks.length > 1 ? `${disks.length} 顆中最高（${shortDisk(disks[0].device.name)}）` : shortDisk(disks[0].device.name)));

    const memDevice = report.devices.find(d => d.kind === 'Memory' && d.sensors.some(s => s.kind === 'Load'));
    if (memDevice) {
      const load = memDevice.sensors.find(s => s.kind === 'Load');
      const used = memDevice.sensors.find(s => /used/i.test(s.name) && s.kind === 'Data');
      const free = memDevice.sensors.find(s => /available/i.test(s.name) && s.kind === 'Data');
      const sub = used && free ? `已用 ${val(used.value, used.unit)}・可用 ${val(free.value, free.unit)}` : '';
      if (load?.value != null) out.push(tile('系統記憶體', load.value, '%', sub));
    }

    const board = pick('SystemTemperature');
    if (board) out.push(tile('主機板溫度', board.value, '°C', board.device.name));
    $('#tiles').innerHTML = out.join('');
  }

  function renderFans(report) {
    const fans = (report?.devices ?? []).flatMap(d => d.fans.map(f => ({ ...f, device: d })));
    $('#fans').closest('.panel').hidden = fans.length === 0;
    $('#fans').innerHTML = fans.map(fanCard).join('');
  }

  function fanCard(f) {
    const duty = f.dutyPercent ?? f.commandedPercent;
    const chips = [`<span class="chip strong">${esc(MODE[f.mode] ?? f.mode)}${f.profile ? `・${esc(PROFILE[f.profile] ?? f.profile)}` : ''}</span>`];
    chips.push(`<span class="chip">${f.controlled ? '軟體控制中' : '交還硬體'}</span>`);
    if (!f.canControl) chips.push('<span class="chip">僅監控</span>');
    if (f.following) chips.push('<span class="chip">同步跟隨</span>');
    if (f.emergency) chips.push('<span class="chip strong tone-critical"><span class="icon" aria-hidden="true">■</span> 緊急全速</span>');

    const aside = [];
    if (f.rpm != null) aside.push(val(f.rpm, 'RPM'));
    if (f.commandedPercent != null && f.dutyPercent != null && Math.abs(f.commandedPercent - f.dutyPercent) >= 0.5) aside.push(`軟體指令 ${pct(f.commandedPercent)}`);
    if (f.demandPercent != null) aside.push(`需求 ${pct(f.demandPercent)}`);

    const meter = duty == null ? '' : `<div class="meter" role="img" aria-label="轉速 ${pct(duty)}">`
      + `<div class="fill" style="width:${Math.max(0, Math.min(100, duty))}%"></div>`
      + (f.demandPercent != null ? `<div class="mark" style="left:calc(${Math.max(0, Math.min(100, f.demandPercent))}% - 1px)" title="需求"></div>` : '')
      + '</div>';

    let table = '';
    const constraints = f.smart?.constraints ?? [];
    if (constraints.length) {
      table = '<div class="table-wrap"><table><thead><tr><th>溫度條件</th><th class="num">目前</th><th class="num">預測</th><th class="num">目標</th><th class="num">需求</th></tr></thead><tbody>'
        + constraints.map(c => `<tr class="${c.governing ? 'governing' : ''}"><td class="name">${esc(c.name)}${c.governing ? ' <span class="chip strong">主導</span>' : ''}${c.stale ? ' <span class="chip">讀不到</span>' : ''}</td>`
          + `<td class="num">${val(c.temperature, '°C')}</td><td class="num">${val(c.predicted, '°C')}</td><td class="num">${val(c.target, '°C')}</td><td class="num">${pct(c.demand)}</td></tr>`).join('')
        + '</tbody></table></div>';
    }

    return `<div class="card"><div class="card-head"><h3>${esc(f.name)}</h3><div class="chips">${chips.join('')}</div></div>`
      + `<div class="big">${duty == null ? '—' : Math.round(duty)}<span class="unit">%</span>${aside.length ? `<span class="aside">${esc(aside.join(' · '))}</span>` : ''}</div>`
      + meter
      + (f.status ? `<p class="status-line">${esc(f.status)}</p>` : '')
      + (f.error ? `<p class="error-line">${esc(f.error)}</p>` : '')
      + (!f.canControl && f.readOnlyReason ? `<p class="status-line">${esc(f.readOnlyReason)}</p>` : '')
      + table + '</div>';
  }

  function renderPower(report) {
    const devices = report?.devices ?? [];
    const cards = [];
    for (const d of devices) {
      for (const p of d.powerLimits) {
        const chips = [`<span class="chip strong">${esc(LIMIT_MODE[p.mode] ?? p.mode)}</span>`];
        if (p.owned) chips.push('<span class="chip">軟體管理中</span>');
        if (p.throttling) chips.push('<span class="chip strong tone-warning"><span class="icon" aria-hidden="true">▲</span> 正在降低功耗上限</span>');
        const ratio = p.drawWatts != null && p.limitWatts ? Math.max(0, Math.min(100, p.drawWatts / p.limitWatts * 100)) : null;
        const range = p.minWatts != null && p.maxWatts != null ? `可調 ${num(p.minWatts, 'W')}–${val(p.maxWatts, 'W')}` : '';
        cards.push(`<div class="card"><div class="card-head"><h3>${esc(p.name)}</h3><div class="chips">${chips.join('')}</div></div>`
          + `<div class="big">${num(p.drawWatts, 'W')}<span class="unit">W</span><span class="aside">上限 ${esc(val(p.limitWatts, 'W'))}${range ? ` · ${esc(range)}` : ''}</span></div>`
          + (ratio != null ? `<div class="meter" role="img" aria-label="目前功耗占上限 ${Math.round(ratio)}%"><div class="fill" style="width:${ratio}%"></div></div>` : '')
          + (p.status ? `<p class="status-line">${esc(p.status)}</p>` : '')
          + (p.governingName ? `<p class="status-line">依據：${esc(p.governingName)}</p>` : '')
          + (p.error ? `<p class="error-line">${esc(p.error)}</p>` : '')
          + '</div>');
      }

      for (const m of d.powerModes) {
        const chips = [m.managed ? '<span class="chip">軟體管理中</span>' : '<span class="chip">不管理</span>'];
        const pending = m.desiredName && m.desiredKey !== m.currentKey ? `（設定為 ${m.desiredName}）` : '';
        cards.push(`<div class="card"><div class="card-head"><h3>${esc(m.name)}</h3><div class="chips">${chips.join('')}</div></div>`
          + `<div class="big">${esc(m.currentName ?? '—')}<span class="aside">${esc(pending)}</span></div>`
          + (m.error ? `<p class="error-line">${esc(m.error)}</p>` : '')
          + '</div>');
      }
    }

    $('#power-panel').hidden = cards.length === 0;
    $('#power').innerHTML = cards.join('');
  }

  // ───────── 感測器總表與電壓（結構只在硬體改變時重建，數值就地更新） ─────────
  function sensorRows(sensors, compact) {
    return sensors.map(s => `<tr data-id="${esc(s.id)}"><td class="name">${esc(s.name)}</td>`
      + '<td class="num" data-f="value"></td><td class="num" data-f="min"></td><td class="num" data-f="max"></td>'
      + (compact ? '' : `<td>${esc(ROLE[s.role] ?? '')}</td><td class="muted">${esc(s.source)}</td>`) + '</tr>').join('');
  }

  // 電壓表依裝置分組：每個裝置一列標題，省下裝置欄（手機上比較寬鬆）
  function groupedRows(sensors) {
    const groups = new Map();
    for (const s of sensors) {
      const list = groups.get(s.device) ?? [];
      list.push(s);
      groups.set(s.device, list);
    }

    return [...groups].map(([device, list]) => `<tr class="group"><td colspan="4">${esc(device.name)}</td></tr>` + sensorRows(list, true)).join('');
  }

  function renderSensors(report, flat) {
    const layoutKey = JSON.stringify([state.filter, flat.map(s => s.id)]);
    if (layoutKey !== state.layoutKey) {
      state.layoutKey = layoutKey;
      const q = state.filter.trim().toLowerCase();
      const html = (report?.devices ?? []).map(d => {
        const deviceMatch = !q || d.name.toLowerCase().includes(q) || (KIND[d.kind] ?? '').includes(q);
        const sensors = flat.filter(s => s.device === d && (deviceMatch || s.name.toLowerCase().includes(q)));
        if (!sensors.length) return '';
        const open = q || state.open.has(d.id) ? ' open' : '';
        return `<details class="device" data-device="${esc(d.id)}"${open}><summary><strong>${esc(d.name)}</strong><span class="chip">${esc(KIND[d.kind] ?? d.kind)}</span>`
          + `<span class="count">${sensors.length} 個感測器</span></summary>`
          + (d.detail ? `<p class="muted small">${esc(d.detail)}</p>` : '')
          + '<div class="table-wrap"><table><thead><tr><th>名稱</th><th class="num">目前</th><th class="num">最低</th><th class="num">最高</th><th>角色</th><th>來源</th></tr></thead><tbody>'
          + sensorRows(sensors, false) + '</tbody></table></div></details>';
      }).join('');
      $('#sensors').innerHTML = html || '<p class="muted">沒有符合的感測器</p>';

      const volts = flat.filter(s => s.kind === 'Voltage' || s.kind === 'Current');
      $('#voltage-panel').hidden = volts.length === 0;
      $('#voltages').innerHTML = volts.length
        ? '<div class="table-wrap"><table><thead><tr><th>名稱</th><th class="num">目前</th><th class="num">最低</th><th class="num">最高</th></tr></thead><tbody>'
          + groupedRows(volts) + '</tbody></table></div><p class="muted small">最低／最高是 FanCenter 這次啟動後的紀錄。</p>'
        : '';

      state.cells = new Map();
      for (const row of document.querySelectorAll('#sensors tr[data-id], #voltages tr[data-id]')) {
        const list = state.cells.get(row.dataset.id) ?? [];
        list.push(row);
        state.cells.set(row.dataset.id, list);
      }
    }

    for (const s of flat) {
      for (const row of state.cells.get(s.id) ?? []) {
        row.querySelector('[data-f="value"]').textContent = val(s.value, s.unit);
        row.querySelector('[data-f="min"]').textContent = val(s.min, s.unit);
        row.querySelector('[data-f="max"]').textContent = val(s.max, s.unit);
      }
    }
  }

  document.addEventListener('toggle', e => {
    const d = e.target;
    if (!(d instanceof HTMLDetailsElement) || !d.dataset.device || state.filter) return;
    if (d.open) state.open.add(d.dataset.device);
    else state.open.delete(d.dataset.device);
    localStorage.setItem('fcw-open', JSON.stringify([...state.open]));
  }, true);

  let filterTimer = 0;
  $('#filter').addEventListener('input', e => {
    clearTimeout(filterTimer);
    filterTimer = setTimeout(() => {
      state.filter = e.target.value;
      if (state.status) renderSensors(state.status.report, flatten(state.status.report));
    }, 150);
  });

  // ───────── 趨勢圖 ─────────
  function renderRangeButtons() {
    for (const b of document.querySelectorAll('#ranges button')) {
      b.setAttribute('aria-pressed', String(Number(b.dataset.seconds) === state.range));
    }

    $('#chart-note').textContent = state.range <= 1800
      ? `每 ${state.status?.web?.pollSeconds ?? 2} 秒一筆。滑過圖表（或聚焦後按左右方向鍵）查看各時間點的數值。`
      : '超過 30 分鐘的範圍畫的是每分鐘平均；滑過圖表可看該分鐘的最低與最高。重要項目的每分鐘資料會存檔，網頁服務重新啟動後仍保留。';
  }

  document.querySelector('#ranges').addEventListener('click', e => {
    const b = e.target.closest('button[data-seconds]');
    if (!b) return;
    state.range = Number(b.dataset.seconds);
    localStorage.setItem('fcw-range', String(state.range));
    renderRangeButtons();
    loadHistory();
  });

  function buildChartFrames() {
    const host = $('#charts');
    host.innerHTML = '';
    state.frames = new Map();
    for (const spec of state.specs) {
      const root = document.createElement('div');
      root.className = 'chart';
      root.innerHTML = `<div class="chart-head"><h3>${esc(spec.title)} <span class="muted small">${esc(spec.unit)}</span></h3><button type="button" aria-pressed="false">表格</button></div>`
        + '<div class="legend"></div><div class="plot-wrap"></div><div class="table-wrap" hidden></div>';
      host.appendChild(root);
      const frame = { spec, root, legend: $('.legend', root), wrap: $('.plot-wrap', root), table: $('.table-wrap', root), button: $('button', root), hoverIndex: null, model: null };
      frame.button.addEventListener('click', () => {
        const on = frame.table.hidden;
        frame.table.hidden = !on;
        frame.button.setAttribute('aria-pressed', String(on));
        drawTable(frame);
      });
      state.frames.set(spec.key, frame);
    }

    renderRangeButtons();
    drawCharts();
  }

  function updateLegends(report, flat) {
    for (const frame of state.frames.values()) {
      const spec = state.specs.find(s => s.key === frame.spec.key) ?? frame.spec;
      const items = spec.series.map(s => `<span class="item"><span class="key" style="background:${s.color}"></span>${esc(s.name)} <span class="val">${specVal(currentValue(s.id, report, flat), spec)}</span></span>`);
      for (const r of spec.refs) {
        const v = currentValue(r.id, report, flat);
        if (v != null) items.push(`<span class="item"><span class="key dashed"></span>${esc(r.name)} <span class="val">${val(v, spec.unit)}</span></span>`);
      }

      frame.legend.innerHTML = items.join('');
    }
  }

  function niceScale(lo, hi, count) {
    if (!(hi - lo > 1e-9)) {
      lo -= 1;
      hi += 1;
    }

    const raw = (hi - lo) / count;
    const mag = 10 ** Math.floor(Math.log10(raw));
    const norm = raw / mag;
    const step = (norm < 1.5 ? 1 : norm < 3 ? 2 : norm < 7 ? 5 : 10) * mag;
    const start = Math.floor(lo / step) * step;
    const end = Math.ceil(hi / step) * step;
    const ticks = [];
    for (let v = start; v <= end + step / 2; v += step) ticks.push(Number(v.toFixed(10)));
    return { lo: start, hi: end, ticks, step };
  }

  function svg(tag, attrs, parent) {
    const el = document.createElementNS(SVGNS, tag);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, v);
    parent?.appendChild(el);
    return el;
  }

  function points(raw, minute) {
    return (raw ?? []).map(a => (minute ? { t: a[0], v: a[1], min: a[2], max: a[3] } : { t: a[0], v: a[1] }));
  }

  function drawCharts() {
    for (const frame of state.frames.values()) drawChart(frame);
  }

  function drawChart(frame) {
    const hist = state.history;
    const spec = frame.spec;
    if (!hist || hist.seconds !== state.range) {
      if (!frame.model) frame.wrap.innerHTML = '<div class="empty-plot">載入中…</div>';
      return;
    }

    const minute = hist.resolution === 'minute';
    const poll = state.status?.web?.pollSeconds ?? 2;
    const t1 = hist.now;
    const t0 = hist.now - hist.seconds;
    const series = spec.series.map(s => ({ ...s, pts: points(hist.series[s.id], minute).filter(p => p.t >= t0 - 60) }));
    const refs = spec.refs.map(r => ({ ...r, pts: points(hist.series[r.id], minute).filter(p => p.t >= t0 - 60) }));
    const all = [...series, ...refs].flatMap(s => s.pts);
    if (!all.length) {
      frame.model = null;
      frame.wrap.innerHTML = '<div class="empty-plot">收集資料中…（網頁服務開始執行後才有趨勢資料）</div>';
      drawTable(frame);
      return;
    }

    const width = Math.max(280, frame.wrap.clientWidth || 600);
    const wide = width >= 560;
    const height = 220;
    const m = { l: 44, r: wide ? 118 : 12, t: 10, b: 24 };
    const pw = width - m.l - m.r;
    const ph = height - m.t - m.b;

    let lo;
    let hi;
    if (spec.fixed) {
      [lo, hi] = spec.fixed;
    } else {
      const values = all.map(p => p.v);
      lo = Math.min(...values);
      hi = Math.max(...values);
      if (spec.zero) lo = 0;
      else lo -= 2;
      hi += spec.zero ? hi * 0.08 : 2;
    }

    const scale = spec.fixed ? { lo, hi, ticks: [0, 25, 50, 75, 100], step: 25 } : niceScale(lo, hi, 4);
    const tickDigits = Math.max(0, -Math.floor(Math.log10(scale.step) + 1e-9));
    const X = t => m.l + ((t - t0) / (t1 - t0)) * pw;
    const Y = v => m.t + ph - ((v - scale.lo) / (scale.hi - scale.lo)) * ph;

    const root = svg('svg', { class: 'plot', width, height, viewBox: `0 0 ${width} ${height}`, tabindex: '0', role: 'img' });
    root.setAttribute('aria-label', `${spec.title}，最近 ${RANGE_TEXT[state.range] ?? ''}：${spec.series.map(s => s.name).join('、')}。聚焦後可用左右方向鍵查看各時間點的數值，也可以按「表格」檢視。`);
    const clipId = `clip-${spec.key}`;
    const defs = svg('defs', {}, root);
    const clip = svg('clipPath', { id: clipId }, defs);
    svg('rect', { x: m.l, y: m.t - 2, width: pw, height: ph + 4 }, clip);

    // 格線與座標
    for (const v of scale.ticks) {
      const y = Y(v);
      svg('line', { x1: m.l, x2: m.l + pw, y1: y, y2: y, stroke: 'currentColor' }, root).style.stroke = v === scale.lo ? 'var(--axis)' : 'var(--grid)';
      const label = svg('text', { x: m.l - 6, y: y + 4, 'text-anchor': 'end' }, root);
      label.textContent = v.toLocaleString('zh-TW', { minimumFractionDigits: tickDigits, maximumFractionDigits: tickDigits });
    }

    const step = state.range <= 600 ? 120 : state.range <= 1800 ? 300 : state.range <= 21600 ? 3600 : 14400;
    const offset = -new Date().getTimezoneOffset() * 60;
    for (let t = Math.ceil((t0 + offset) / step) * step - offset; t <= t1; t += step) {
      const x = X(t);
      const label = svg('text', { x, y: height - 6, 'text-anchor': 'middle' }, root);
      label.textContent = fmtTime.format(t * 1000);
    }

    // 中斷超過預期間隔的資料（FanCenter 停止、重新開機），不畫成連續線
    const gap = minute ? 180 : Math.max(10, poll * 4);
    const pathOf = pts => {
      let d = '';
      let prev = null;
      for (const p of pts) {
        d += `${prev && p.t - prev.t <= gap ? 'L' : 'M'}${X(p.t).toFixed(1)} ${Y(p.v).toFixed(1)}`;
        prev = p;
      }

      return d;
    };

    const plot = svg('g', { 'clip-path': `url(#${clipId})` }, root);
    for (const r of refs) {
      if (!r.pts.length) continue;
      const path = svg('path', { d: pathOf(r.pts), fill: 'none', 'stroke-width': 1.5, 'stroke-dasharray': '6 4' }, plot);
      path.style.stroke = 'var(--text-2)';
    }

    for (const s of series) {
      if (!s.pts.length) continue;
      const path = svg('path', { d: pathOf(s.pts), fill: 'none', 'stroke-width': 2, 'stroke-linejoin': 'round', 'stroke-linecap': 'round' }, plot);
      path.style.stroke = s.color;
    }

    // 寬畫面：線尾直接標名稱（重疊時錯開並畫引線）
    if (wide) {
      const labels = [...series.map(s => ({ s, name: s.name, ref: false })), ...refs.map(r => ({ s: r, name: r.name, ref: true }))]
        .filter(l => l.s.pts.length)
        .map(l => {
          const last = l.s.pts[l.s.pts.length - 1];
          return { ...l, x: X(last.t), y0: Y(last.v), y: Y(last.v) };
        })
        .sort((a, b) => a.y0 - b.y0);
      for (let i = 1; i < labels.length; i++) labels[i].y = Math.max(labels[i].y, labels[i - 1].y + 15);
      const overflow = labels.length ? labels[labels.length - 1].y - (m.t + ph) : 0;
      if (overflow > 0) for (const l of labels) l.y -= overflow;
      for (let i = labels.length - 2; i >= 0; i--) labels[i].y = Math.min(labels[i].y, labels[i + 1].y - 15);
      for (const l of labels) {
        const lx = m.l + pw + 10;
        if (Math.abs(l.y - l.y0) > 2 || l.x < m.l + pw - 4) {
          const leader = svg('path', { d: `M${(l.x + 3).toFixed(1)} ${l.y0.toFixed(1)}L${lx - 3} ${l.y.toFixed(1)}`, fill: 'none', 'stroke-width': 1 }, root);
          leader.style.stroke = 'var(--axis)';
        }

        const text = svg('text', { x: lx, y: l.y + 4, class: 'end-label' }, root);
        text.textContent = fitText(l.name, m.r - 10);
        if (text.textContent !== l.name) svg('title', {}, text).textContent = l.name;
      }
    }

    // 滑過：十字線找最近的時間點
    const base = [...series, ...refs].reduce((a, b) => (b.pts.length > a.pts.length ? b : a), { pts: [] }).pts;
    const times = base.map(p => p.t).filter(t => t >= t0);
    const cross = svg('line', { y1: m.t, y2: m.t + ph, 'stroke-width': 1, visibility: 'hidden' }, root);
    cross.style.stroke = 'var(--text-2)';
    const dots = series.map(s => {
      const dot = svg('circle', { r: 4, 'stroke-width': 2, visibility: 'hidden' }, root);
      dot.style.fill = s.color;
      dot.style.stroke = 'var(--surface)';
      return dot;
    });
    const hit = svg('rect', { x: m.l, y: m.t, width: pw, height: ph, fill: 'transparent' }, root);

    const tooltip = document.createElement('div');
    tooltip.className = 'tooltip';
    tooltip.hidden = true;

    frame.model = { series, refs, times, minute, gap };
    const nearest = (pts, t) => {
      let lo2 = 0;
      let hi2 = pts.length - 1;
      if (hi2 < 0) return null;
      while (lo2 < hi2) {
        const mid = (lo2 + hi2) >> 1;
        if (pts[mid].t < t) lo2 = mid + 1;
        else hi2 = mid;
      }

      const cands = [pts[lo2], pts[lo2 - 1]].filter(Boolean);
      const best = cands.reduce((a, b) => (Math.abs(b.t - t) < Math.abs(a.t - t) ? b : a));
      return Math.abs(best.t - t) <= gap ? best : null;
    };

    const show = index => {
      if (index == null || !times.length) {
        cross.setAttribute('visibility', 'hidden');
        dots.forEach(d => d.setAttribute('visibility', 'hidden'));
        tooltip.hidden = true;
        frame.hoverIndex = null;
        return;
      }

      index = Math.max(0, Math.min(times.length - 1, index));
      frame.hoverIndex = index;
      const t = times[index];
      const x = X(t);
      cross.setAttribute('x1', x);
      cross.setAttribute('x2', x);
      cross.setAttribute('visibility', 'visible');
      const rows = [];
      series.forEach((s, i) => {
        const p = nearest(s.pts, t);
        if (!p) {
          dots[i].setAttribute('visibility', 'hidden');
          rows.push(`<div class="row"><span class="key" style="background:${s.color}"></span>${esc(s.name)}<b>—</b></div>`);
          return;
        }

        dots[i].setAttribute('cx', X(p.t));
        dots[i].setAttribute('cy', Y(p.v));
        dots[i].setAttribute('visibility', 'visible');
        const extra = minute && p.max != null ? `（${specVal(p.min, spec)}–${specVal(p.max, spec)}）` : '';
        rows.push(`<div class="row"><span class="key" style="background:${s.color}"></span>${esc(s.name)}<b>${specVal(p.v, spec)}${extra}</b></div>`);
      });
      for (const r of refs) {
        const p = nearest(r.pts, t);
        if (p) rows.push(`<div class="row"><span class="key dashed"></span>${esc(r.name)}<b>${val(p.v, spec.unit)}</b></div>`);
      }

      const head = minute ? `${fmtDateTime.format(t * 1000)}（每分鐘平均）` : fmtTimeSec.format(t * 1000);
      tooltip.innerHTML = `<div class="t">${head}</div>${rows.join('')}`;
      tooltip.hidden = false;
      const tw = tooltip.offsetWidth;
      tooltip.style.left = `${x + 12 + tw > width ? Math.max(0, x - 12 - tw) : x + 12}px`;
    };

    const indexAt = clientX => {
      const rect = root.getBoundingClientRect();
      const t = t0 + ((clientX - rect.left - m.l) / pw) * (t1 - t0);
      let best = 0;
      for (let i = 1; i < times.length; i++) if (Math.abs(times[i] - t) < Math.abs(times[best] - t)) best = i;
      return best;
    };

    hit.addEventListener('pointermove', e => show(indexAt(e.clientX)));
    hit.addEventListener('pointerdown', e => show(indexAt(e.clientX)));
    root.addEventListener('pointerleave', () => show(null));
    root.addEventListener('blur', () => show(null));
    root.addEventListener('keydown', e => {
      if (!times.length) return;
      const i = frame.hoverIndex ?? times.length - 1;
      const big = Math.max(1, Math.round(times.length / 20));
      if (e.key === 'ArrowLeft') show(i - (e.shiftKey ? big : 1));
      else if (e.key === 'ArrowRight') show(i + (e.shiftKey ? big : 1));
      else if (e.key === 'Home') show(0);
      else if (e.key === 'End') show(times.length - 1);
      else if (e.key === 'Escape') show(null);
      else return;
      e.preventDefault();
    });

    const hovered = frame.hoverIndex;
    frame.wrap.replaceChildren(root, tooltip);
    if (hovered != null && times.length) show(Math.min(hovered, times.length - 1));
    drawTable(frame);
  }

  function drawTable(frame) {
    if (frame.table.hidden) return;
    const model = frame.model;
    if (!model || !model.times.length) {
      frame.table.innerHTML = '<p class="muted small">還沒有資料</p>';
      return;
    }

    const spec = frame.spec;
    const n = Math.min(30, model.times.length);
    const picks = [];
    for (let i = 0; i < n; i++) picks.push(model.times[model.times.length - 1 - Math.round(i * (model.times.length - 1) / Math.max(1, n - 1))]);
    const unique = [...new Set(picks)];
    const cols = [...model.series, ...model.refs];
    const at = (pts, t) => pts.find(p => p.t === t) ?? null;
    const head = `<tr><th>時間</th>${cols.map(c => `<th class="num">${esc(c.name)}</th>`).join('')}</tr>`;
    const body = unique.map(t => `<tr><td>${model.minute ? fmtDateTime.format(t * 1000) : fmtTimeSec.format(t * 1000)}</td>`
      + cols.map(c => `<td class="num">${specVal(at(c.pts, t)?.v ?? null, spec)}</td>`).join('') + '</tr>').join('');
    frame.table.innerHTML = `<table><thead>${head}</thead><tbody>${body}</tbody></table>`
      + `<p class="muted small">${model.minute ? '每分鐘平均' : '原始讀數'}，由新到舊，最多 30 列（平均分布在整個範圍）。</p>`;
  }

  let resizeFrame = 0;
  new ResizeObserver(() => {
    cancelAnimationFrame(resizeFrame);
    resizeFrame = requestAnimationFrame(drawCharts);
  }).observe($('#charts'));

  // ───────── 啟動：先試著讀狀態，未登入就顯示登入頁 ─────────
  renderRangeButtons();
  state.active = true;
  api('/api/status').then(s => {
    state.status = s;
    $('#login').hidden = true;
    $('#app').hidden = false;
    render();
    state.statusTimer = setTimeout(loadStatus, Math.max(2000, (s.web?.pollSeconds ?? 2) * 1000));
  }).catch(e => {
    if (e instanceof AuthError) showLogin();
    else {
      state.active = false;
      $('#login').hidden = false;
      $('#login-error').textContent = '連不上伺服器，請稍後重新整理';
    }
  });
})();

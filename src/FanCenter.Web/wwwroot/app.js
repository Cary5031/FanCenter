'use strict';

// FanCenter 狀態網頁：唯讀。資料來自 /api/status（每 2 秒）與 /api/history（趨勢圖）。
// 外觀比照桌面程式的 HUD：弧形儀表、旋轉的風扇、發光橫條。結構只在硬體改變時重建，數值就地更新（才有滑動動畫）。
(() => {
  const $ = (sel, el = document) => el.querySelector(sel);
  const ESC = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' };
  const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ESC[c]);
  const SVGNS = 'http://www.w3.org/2000/svg';

  const MODE = { Auto: '自動', Manual: '手動', Curve: '曲線', Smart: '智慧' };
  const PROFILE = { Quiet: '靜音', Balanced: '平衡', Performance: '效能' };
  const LIMIT_MODE = { Unmanaged: '不管理', Manual: '固定上限', Smart: '智慧調節' };
  const KIND = { Cpu: '處理器', Gpu: '顯示晶片', Motherboard: '主機板', Laptop: '筆電', Memory: '記憶體', Storage: '儲存裝置', Cooler: '散熱器', Psu: '電源', Battery: '電池', Ups: '不斷電系統', Network: '網路', Other: '其他' };
  const ROLE = {
    CpuTemperature: 'CPU 溫度', CpuPower: 'CPU 功耗', CpuLoad: 'CPU 負載', GpuCoreTemperature: 'GPU 核心', GpuHotSpotTemperature: 'GPU 熱點',
    GpuMemoryTemperature: '顯示記憶體', GpuPower: 'GPU 功耗', GpuLoad: 'GPU 負載', GpuMemoryControllerLoad: '記憶體控制器', GpuThrottleReasons: '降頻原因',
    SystemTemperature: '系統溫度', StorageTemperature: '儲存裝置', GpuPowerState: '電源狀態', MemoryModuleTemperature: '記憶體模組',
    GpuMemoryUsed: '顯示記憶體已用', GpuMemoryTotal: '顯示記憶體總量', GpuSharedMemoryUsed: '共用記憶體已用', GpuSharedMemoryTotal: '共用記憶體上限',
    UpsLoad: 'UPS 負載', UpsPower: 'UPS 輸出功率', UpsInputVoltage: 'UPS 輸入電壓', UpsOutputVoltage: 'UPS 輸出電壓', UpsBatteryVoltage: 'UPS 電池電壓',
    UpsCharge: 'UPS 電量', UpsRuntime: 'UPS 可撐時間', UpsAcPresent: 'UPS 供電來源', UpsLowTransfer: 'UPS 電壓下限', UpsHighTransfer: 'UPS 電壓上限', UpsOverload: 'UPS 過載', UpsAvr: 'UPS 電壓調節',
    PsuPower: '電源輸出功率', PsuLoad: '電源負載', PsuVoltage: '電源 12V 電壓', PsuCurrent: '電源 12V 電流', UpsOtherPower: '主機與其他設備用電（估算）',
  };
  const SEVERITY = { Critical: ['c-red', '■', '嚴重'], Warning: ['c-amber', '▲', '警告'], Info: ['c-cyan', '●', '訊息'] };
  const RANGE_TEXT = { 600: '10 分鐘', 1800: '30 分鐘', 21600: '6 小時', 86400: '24 小時' };

  // 角色色（儀表、橫條）：實際色值是 CSS 變數，由各風格決定（app.css 的預設值與桌面程式的 Ui 色票相同）
  const ROLE_COLOR = {
    CpuTemperature: 'var(--r-cpu)', GpuCoreTemperature: 'var(--r-gpu-core)', GpuHotSpotTemperature: 'var(--r-gpu-hot)', GpuMemoryTemperature: 'var(--r-gpu-mem)',
    SystemTemperature: 'var(--r-system)', MemoryModuleTemperature: 'var(--r-dimm)', StorageTemperature: 'var(--r-ssd)',
  };
  const BAR = {
    power: 'var(--b-power)', cpuLoad: 'var(--b-cpu)', core: 'var(--b-core)', memCtrl: 'var(--b-memctrl)', duty: 'var(--b-duty)', system: 'var(--b-system)',
    memory: 'var(--b-memory)', storage: 'var(--b-storage)', vram: 'var(--b-vram)', shared: 'var(--b-shared)',
  };
  // 沒有智慧控溫條件時，用桌面程式各角色的預設臨界溫度畫紅色區段
  const DEFAULT_CRITICAL = {
    GpuHotSpotTemperature: 102, GpuMemoryTemperature: 106, GpuCoreTemperature: 90, CpuTemperature: 98,
    SystemTemperature: 60, StorageTemperature: 82, MemoryModuleTemperature: 72,
  };

  const UI_FONT = '"Microsoft JhengHei UI", "Microsoft JhengHei", "PingFang TC", "Noto Sans TC", "Segoe UI", system-ui, sans-serif';
  const fmtTime = new Intl.DateTimeFormat('zh-TW', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
  const fmtTimeSec = new Intl.DateTimeFormat('zh-TW', { hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' });
  const fmtDateTime = new Intl.DateTimeFormat('zh-TW', { month: 'numeric', day: 'numeric', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
  const fmtDate = new Intl.DateTimeFormat('zh-TW', { year: 'numeric', month: '2-digit', day: '2-digit', weekday: 'short' });

  const savedRange = Number(localStorage.getItem('fcw-range'));
  const state = {
    status: null,
    history: null,
    error: null,
    clockOffset: 0,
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

  // 畫面元件的快取：key 改變（硬體增減）才重建
  const ui = { gpu: { key: null }, cpu: { key: null }, mem: { key: null }, ups: { key: null }, fanKey: null, fanTiles: [], spinners: [], powerKey: null, power: [] };
  let uid = 0;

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
    if (unit === 'MHz' || unit === 'RPM' || unit === '次' || unit === '小時' || unit === '分鐘') return 0;
    if (unit === '%') return a >= 100 ? 0 : 1;
    return a >= 100 ? 0 : a >= 10 ? 1 : 2;
  }

  const fixed = (v, d) => v.toLocaleString('zh-TW', { minimumFractionDigits: d, maximumFractionDigits: d });

  function num(v, unit) {
    if (v == null || !Number.isFinite(v)) return '—';
    return fixed(v, digits(unit, v));
  }

  function val(v, unit) {
    if (v == null || !Number.isFinite(v)) return '—';
    const tight = unit === '%' || unit === '°C';
    return num(v, unit) + (unit ? (tight ? '' : ' ') + unit : '');
  }

  // 卡片上的數據列：% 取整數，其餘一位小數（100 以上取整數）
  function short(v, unit) {
    if (v == null || !Number.isFinite(v)) return '—';
    return fixed(v, unit === '%' || Math.abs(v) >= 100 ? 0 : 1);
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
  const finite = v => v != null && Number.isFinite(v);
  const clamp01 = v => (Number.isFinite(v) ? Math.max(0, Math.min(1, v)) : 0);
  // 容量換算成 GB（感測器的單位可能是 MB 或 GB）
  const gigabytes = s => (finite(s?.value) ? (s.unit === 'MB' ? s.value / 1024 : s.value) : null);
  const VRAM_TIP = '專用顯示記憶體：獨立顯示卡是卡上的 VRAM；內建顯示晶片是 BIOS 從系統記憶體劃出來的固定區域。';
  const SHARED_TIP = '共用 GPU 記憶體：顯示晶片從系統記憶體借用的部分（Windows 統計，和工作管理員相同）。';

  // 風扇轉速表、需求是整數百分比，不顯示小數
  const pct = v => (finite(v) ? `${Math.round(v)}%` : '—');
  const specVal = (v, spec) => (spec.int ? pct(v) : val(v, spec.unit));

  // 文字超出可用寬度時截斷（用畫布量實際寬度）
  let measureCtx = null;
  function textWidth(text, font = `12px ${UI_FONT}`) {
    measureCtx ??= document.createElement('canvas').getContext('2d');
    measureCtx.font = font;
    return measureCtx.measureText(text).width;
  }

  function fitText(text, maxWidth, font) {
    if (textWidth(text, font) <= maxWidth) return text;
    const chars = [...text];
    while (chars.length > 1 && textWidth(`${chars.join('')}…`, font) > maxWidth) chars.pop();
    return `${chars.join('').trimEnd()}…`;
  }

  function svg(tag, attrs, parent) {
    const el = document.createElementNS(SVGNS, tag);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, v);
    parent?.appendChild(el);
    return el;
  }

  function polar(cx, cy, r, deg) {
    const a = (deg * Math.PI) / 180;
    return [cx + r * Math.cos(a), cy + r * Math.sin(a)];
  }

  const pt = (cx, cy, r, deg) => polar(cx, cy, r, deg).map(v => v.toFixed(2)).join(' ');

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
      setStatus(await api('/api/status'));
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

  function setStatus(s) {
    state.status = s;
    const now = ms(s.web?.nowUtc);
    if (Number.isFinite(now)) state.clockOffset = now - Date.now();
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

  // 標題列的時鐘：主機時間（以伺服器時間校正），用瀏覽器的時區顯示
  function tickClock() {
    if (!state.active || document.hidden) return;
    const now = Date.now() + state.clockOffset;
    $('#clock').textContent = fmtTimeSec.format(now);
  }

  setInterval(tickClock, 1000);

  // ───────── 資料整理 ─────────
  function flatten(report) {
    return (report?.devices ?? []).flatMap(d => d.sensors.map(s => ({ ...s, device: d })));
  }

  function shortGpu(name) {
    return name.replace(/\((TM|R)\)/gi, '').replace(/^(AMD|NVIDIA|Intel\(R\)|Intel)\s+/i, '').replace(/\s+Graphics$/i, '').replace(/^GeForce\s+/i, '').replace(/\s+/g, ' ').trim();
  }

  function shortCpu(name) {
    return name.replace(/\((TM|R)\)/gi, '').replace(/\s+w\/.*$/i, '').replace(/\s+with\s+Radeon.*$/i, '').replace(/\s+\d+-Core Processor$/i, '').replace(/\s+Processor$/i, '').replace(/\s+/g, ' ').trim();
  }

  function shortDisk(name) {
    const words = name.split(/\s+/);
    return words.length > 1 ? `${words[0]} ${words[1].slice(0, 10)}` : name.slice(0, 18);
  }

  function context(report, flat) {
    const fans = (report?.devices ?? []).flatMap(d => d.fans.map(f => ({ ...f, device: d })));
    const constraints = new Map();
    for (const f of fans) {
      for (const c of f.smart?.constraints ?? []) {
        const prev = constraints.get(c.sensorId);
        if (!prev || (c.governing && !prev.governing)) constraints.set(c.sensorId, c);
      }
    }

    const limits = (report?.devices ?? []).flatMap(d => d.powerLimits);
    return { report, flat, fans, constraints, limits };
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
    if (chip.length) specs.push({ key: 'chip', title: '處理器・顯示晶片溫度', unit: '°C', series: chip, refs: [] });

    const mem = [
      ...flat.filter(s => s.role === 'MemoryModuleTemperature').map(s => ({ id: s.id, name: s.name })),
      ...flat.filter(s => s.role === 'StorageTemperature').map(s => ({ id: s.id, name: `SSD ${shortDisk(s.device.name)}` })),
    ];
    if (mem.length) specs.push({ key: 'mem', title: '記憶體模組・SSD 溫度', unit: '°C', series: mem, refs: [] });

    const fans = report.devices.flatMap(d => d.fans.map(f => ({ id: `fan:${f.id}`, name: f.name })));
    if (fans.length) specs.push({ key: 'fans', title: '風扇轉速', unit: '%', int: true, fixed: [0, 100], series: fans, refs: [] });

    const power = [];
    const cpuPower = firstRole('CpuPower');
    if (cpuPower) power.push({ id: cpuPower.id, name: 'CPU 封裝' });
    for (const d of gpus) {
      const p = d.sensors.find(s => s.kind === 'Power' && /ASIC|Board|板卡/i.test(s.name)) ?? d.sensors.find(s => s.role === 'GpuPower');
      if (p) power.push({ id: p.id, name: shortGpu(d.name) });
    }

    const refs = report.devices.flatMap(d => d.powerLimits.map(p => ({ id: `limit:${p.id}`, name: d.kind === 'Cpu' ? 'CPU 上限' : `${shortGpu(d.name)} 上限` })));
    if (power.length) specs.push({ key: 'power', title: '功耗', unit: 'W', zero: true, series: power, refs: refs.slice(0, 3) });

    const load = [];
    const cpuLoad = firstRole('CpuLoad');
    if (cpuLoad) load.push({ id: cpuLoad.id, name: 'CPU' });
    for (const d of gpus) {
      const l = d.sensors.find(s => s.role === 'GpuLoad');
      if (l) load.push({ id: l.id, name: shortGpu(d.name) });
    }

    const sysMem = flat.find(s => s.device.kind === 'Memory' && s.kind === 'Load');
    if (sysMem) load.push({ id: sysMem.id, name: '系統記憶體' });
    if (load.length) specs.push({ key: 'load', title: '負載・記憶體用量', unit: '%', fixed: [0, 100], series: load, refs: [] });

    // 類別色固定 6 個（驗證過的調色盤），超過的系列不畫（數值仍在感測器總表）
    for (const spec of specs) {
      spec.series = spec.series.slice(0, 6);
      spec.series.forEach((s, i) => { s.color = `var(--s${i + 1})`; });
    }

    return specs;
  }

  // ───────── HUD 元件：弧形儀表（與桌面程式 ArcGauge 相同的幾何） ─────────
  const GA = { w: 160, h: 142, cx: 80, cy: 84, r: 66, t: 7.2, min: 20, max: 110, start: 150, sweep: 240 };
  const gaugeAngle = v => GA.start + GA.sweep * clamp01((v - GA.min) / (GA.max - GA.min));

  function arcD(r, a0, a1) {
    return `M${pt(GA.cx, GA.cy, r, a0)}A${r} ${r} 0 ${a1 - a0 > 180 ? 1 : 0} 1 ${pt(GA.cx, GA.cy, r, a1)}`;
  }

  function createGauge() {
    const id = `fcg${++uid}`;
    const el = document.createElement('div');
    el.className = 'gauge';
    const root = svg('svg', { viewBox: `0 0 ${GA.w} ${GA.h}`, role: 'img' }, el);
    const grad = svg('linearGradient', { id, gradientUnits: 'userSpaceOnUse' }, svg('defs', {}, root));
    svg('stop', { offset: 0, class: 's0' }, grad);
    svg('stop', { offset: 1, class: 's1' }, grad);

    const ticks = svg('g', {}, root);
    const r1 = GA.r - GA.t - 4;
    for (let i = 0; i <= 40; i++) {
      const a = GA.start + (GA.sweep * i) / 40;
      const major = i % 10 === 0;
      const [x1, y1] = polar(GA.cx, GA.cy, r1, a);
      const [x2, y2] = polar(GA.cx, GA.cy, r1 - (major ? 7 : 3.5), a);
      svg('line', { x1: x1.toFixed(2), y1: y1.toFixed(2), x2: x2.toFixed(2), y2: y2.toFixed(2), class: major ? 'tick major' : 'tick' }, ticks);
    }

    const full = arcD(GA.r, GA.start, GA.start + GA.sweep);
    svg('path', { d: full, class: 'track', 'stroke-width': GA.t, 'stroke-linecap': 'round' }, root);
    const crit = svg('path', { class: 'crit-zone' }, root);
    const body = svg('g', {}, root);
    const layer = (cls, w) => svg('path', { d: full, class: cls, pathLength: 100, 'stroke-width': w, 'stroke-linecap': 'round' }, body);
    const layers = [layer('glow2', GA.t * 2.6), layer('glow1', GA.t * 1.5), layer('arc', GA.t)];
    layers[2].setAttribute('stroke', `url(#${id})`);

    // 目標：軌道外側的青綠三角形＋橫跨軌道的線；預測：紫色點；目前值：光點。都畫在 0° 再旋轉到位置
    const x = GA.cx + GA.r;
    const out = GA.r + GA.t / 2;
    const target = svg('g', { class: 'target' }, root);
    svg('path', { d: `M${GA.cx + out + 2} ${GA.cy}L${GA.cx + out + 9} ${GA.cy - 4}L${GA.cx + out + 9} ${GA.cy + 4}Z` }, target);
    svg('line', { x1: GA.cx + GA.r - GA.t / 2 - 1, y1: GA.cy, x2: GA.cx + out + 1, y2: GA.cy }, target);
    const pred = svg('g', { class: 'pred' }, root);
    svg('circle', { cx: x, cy: GA.cy, r: GA.t * 0.8, class: 'pred-halo' }, pred);
    svg('circle', { cx: x, cy: GA.cy, r: GA.t * 0.38, class: 'pred-dot' }, pred);
    const tip = svg('g', { class: 'tip' }, body);
    svg('circle', { cx: x, cy: GA.cy, r: GA.t * 1.2, class: 'tip-halo' }, tip);
    svg('circle', { cx: x, cy: GA.cy, r: GA.t * 0.38, class: 'tip-dot' }, tip);
    for (const g of [target, pred, tip]) {
      g.style.transformOrigin = `${GA.cx}px ${GA.cy}px`;
      g.style.transform = `rotate(${GA.start}deg)`;
    }

    const value = svg('text', { x: GA.cx, y: GA.cy + 9, 'text-anchor': 'middle' }, root);
    const numEl = svg('tspan', { class: 'g-num' }, value);
    svg('tspan', { class: 'g-unit', dx: 2 }, value).textContent = '°C';
    const label = svg('text', { x: GA.cx, y: GA.cy + 27, 'text-anchor': 'middle', class: 'g-label' }, root);
    const sub = svg('text', { x: GA.cx, y: (GA.cy + GA.r * 0.62 + 9).toFixed(1), 'text-anchor': 'middle', class: 'g-sub' }, root);
    return { el, root, grad, crit, body, layers, target, pred, tip, numEl, label, sub, labelText: null, subText: null };
  }

  function updateGauge(g, s) {
    g.el.style.setProperty('--accent', s.accent);
    const has = finite(s.value);
    const crit = has && finite(s.critical) && s.value >= s.critical;
    const warn = has && !crit && finite(s.target) && s.value > s.target + 0.5;
    g.el.classList.toggle('crit', crit);
    g.el.classList.toggle('warn', warn);
    g.body.classList.toggle('empty', !has);

    const a = has ? gaugeAngle(s.value) : GA.start;
    const dash = `${(((a - GA.start) / GA.sweep) * 100).toFixed(2)} 100`;
    for (const l of g.layers) l.style.strokeDasharray = dash;
    const [x1, y1] = polar(GA.cx, GA.cy, GA.r, GA.start);
    const [x2, y2] = polar(GA.cx, GA.cy, GA.r, Math.max(a, GA.start + 1));
    g.grad.setAttribute('x1', x1.toFixed(1));
    g.grad.setAttribute('y1', y1.toFixed(1));
    g.grad.setAttribute('x2', x2.toFixed(1));
    g.grad.setAttribute('y2', y2.toFixed(1));
    g.tip.style.transform = `rotate(${a.toFixed(2)}deg)`;

    const critOn = finite(s.critical) && s.critical < GA.max;
    g.crit.style.display = critOn ? '' : 'none';
    if (critOn) g.crit.setAttribute('d', arcD(GA.r + GA.t / 2 + 4, gaugeAngle(s.critical), GA.start + GA.sweep));
    g.target.style.display = finite(s.target) ? '' : 'none';
    if (finite(s.target)) g.target.style.transform = `rotate(${gaugeAngle(s.target).toFixed(2)}deg)`;
    const showPred = has && finite(s.predicted) && Math.abs(s.predicted - s.value) >= 0.5;
    g.pred.style.display = showPred ? '' : 'none';
    if (showPred) g.pred.style.transform = `rotate(${gaugeAngle(s.predicted).toFixed(2)}deg)`;

    g.numEl.textContent = has ? String(Math.round(s.value)) : '—';
    if (g.labelText !== s.label) {
      g.labelText = s.label;
      g.label.textContent = fitText(s.label, GA.r * 1.7, `11px ${UI_FONT}`);
    }

    const sub = finite(s.target)
      ? `目標 ${Math.round(s.target)}°C${finite(s.predicted) ? ` · 預測 ${Math.round(s.predicted)}°C` : ''}`
      : finite(s.peak) ? `峰值 ${Math.round(s.peak)}°C` : '';
    if (g.subText !== sub) {
      g.subText = sub;
      g.sub.textContent = fitText(sub, GA.r * 1.8, `10px ${UI_FONT}`);
    }

    const parts = [`${s.title ?? s.label}：${has ? val(s.value, '°C') : '沒有讀數'}`];
    if (finite(s.target)) parts.push(`目標 ${val(s.target, '°C')}`);
    if (finite(s.predicted)) parts.push(`預測 ${val(s.predicted, '°C')}`);
    if (finite(s.critical)) parts.push(`臨界 ${val(s.critical, '°C')}`);
    if (finite(s.peak)) parts.push(`峰值 ${val(s.peak, '°C')}`);
    g.root.setAttribute('aria-label', parts.join('，'));
  }

  function gaugeSpec(sensor, label, ctx, title) {
    const c = ctx.constraints.get(sensor.id);
    return {
      key: sensor.id,
      label,
      title,
      accent: ROLE_COLOR[sensor.role] ?? 'var(--cyan)',
      value: sensor.value,
      peak: sensor.max,
      target: c?.target ?? null,
      critical: c?.critical ?? DEFAULT_CRITICAL[sensor.role] ?? 95,
      predicted: c?.predicted ?? null,
    };
  }

  // 溫度數據列的顏色：達臨界紅色、超過目標琥珀色
  function tempTone(sensor, ctx) {
    if (!sensor || !finite(sensor.value)) return null;
    const c = ctx.constraints.get(sensor.id);
    const critical = c?.critical ?? DEFAULT_CRITICAL[sensor.role];
    if (finite(critical) && sensor.value >= critical) return 'alarm';
    if (finite(c?.target) && sensor.value > c.target + 0.5) return 'warn';
    return null;
  }

  // ───────── HUD 元件：風扇（與桌面程式 FanSpinner 相同的扇葉幾何） ─────────
  const SP = { ring: 29, blade: 21.5, hub: 6.5 };
  const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)');

  function bladePath(a) {
    const R = SP.blade;
    const h = SP.hub * 0.92;
    const P = (r, d) => pt(32, 32, r, d);
    return `M${P(h, a - 18)}C${P(R * 0.55, a - 12)} ${P(R * 0.9, a - 6)} ${P(R, a + 8)}`
      + `A${R} ${R} 0 0 1 ${P(R * 0.98, a + 40)}C${P(R * 0.75, a + 34)} ${P(R * 0.45, a + 32)} ${P(h, a + 22)}Z`;
  }

  function createSpinner() {
    const id = `fcs${++uid}`;
    const root = svg('svg', { class: 'spinner', viewBox: '0 0 64 64', 'aria-hidden': 'true' });
    const grad = svg('radialGradient', { id, gradientUnits: 'userSpaceOnUse', cx: 32, cy: 32, r: SP.blade }, svg('defs', {}, root));
    svg('stop', { offset: 0, class: 'bs0' }, grad);
    svg('stop', { offset: 1, class: 'bs1' }, grad);
    svg('circle', { cx: 32, cy: 32, r: SP.ring, class: 'ring-track', 'stroke-width': 3 }, root);
    const ring = { cx: 32, cy: 32, r: SP.ring, pathLength: 100, transform: 'rotate(-90 32 32)', 'stroke-linecap': 'round' };
    const glow = svg('circle', { ...ring, class: 'ring-glow', 'stroke-width': 7 }, root);
    const arc = svg('circle', { ...ring, class: 'ring', 'stroke-width': 3 }, root);
    for (let i = 0; i < 24; i++) {
      const [x1, y1] = polar(32, 32, 23.4, i * 15);
      const [x2, y2] = polar(32, 32, 25.4, i * 15);
      svg('line', { x1: x1.toFixed(2), y1: y1.toFixed(2), x2: x2.toFixed(2), y2: y2.toFixed(2), class: 'ftick' }, root);
    }

    const blades = svg('g', {}, root);
    for (let i = 0; i < 7; i++) svg('path', { d: bladePath((i * 360) / 7), class: 'blade', fill: `url(#${id})` }, blades);
    svg('circle', { cx: 32, cy: 32, r: SP.hub, class: 'hub' }, root);
    svg('circle', { cx: 32, cy: 32, r: 2, class: 'hub-dot' }, root);
    const sp = { root, ring: [glow, arc], blades, angle: Math.random() * 360, speed: 0, target: 0 };
    blades.setAttribute('transform', `rotate(${sp.angle.toFixed(1)} 32 32)`);
    return sp;
  }

  // 轉速：桌面程式是 60 + RPM × 0.27 度／秒；讀不到 RPM 時用轉速百分比換算（100% ≈ 4000 RPM）
  function updateSpinner(sp, fan) {
    const duty = fan.dutyPercent ?? fan.commandedPercent;
    const dash = `${(clamp01((duty ?? 0) / 100) * 100).toFixed(1)} 100`;
    for (const c of sp.ring) c.style.strokeDasharray = dash;
    const rpm = fan.rpm ?? (finite(duty) ? duty * 40 : 0);
    sp.target = rpm < 30 ? 0 : 60 + rpm * 0.27;
    kickSpin();
  }

  let spinFrame = 0;
  let spinLast = 0;
  function kickSpin() {
    if (spinFrame || reduceMotion.matches) return;
    spinLast = 0;
    spinFrame = requestAnimationFrame(spinStep);
  }

  function spinStep(t) {
    const dt = spinLast ? Math.min(0.1, (t - spinLast) / 1000) : 0;
    spinLast = t;
    let busy = false;
    for (const sp of ui.spinners) {
      sp.speed += (sp.target - sp.speed) * Math.min(1, dt * 1.5);
      if (sp.target === 0 && sp.speed < 1) sp.speed = 0;
      if (sp.speed) {
        sp.angle = (sp.angle + sp.speed * dt) % 360;
        sp.blades.setAttribute('transform', `rotate(${sp.angle.toFixed(1)} 32 32)`);
        busy = true;
      }

      if (sp.target) busy = true;
    }

    spinFrame = busy && !reduceMotion.matches ? requestAnimationFrame(spinStep) : 0;
  }

  // ───────── HUD 元件：數據列＋發光橫條 ─────────
  // bar: false 時不畫橫條（例如沒有上限可比的數值）
  function metricHtml(m) {
    return `<div class="metric" data-m="${esc(m.key)}"><div class="m-top"><span class="m-label">${esc(m.label)}</span>`
      + `<span class="m-right"><span class="m-detail"></span><span class="m-val"></span><span class="m-unit">${esc(m.unit ?? '')}</span></span></div>`
      + (m.bar === false ? '' : '<div class="gbar" aria-hidden="true"><div class="fill"></div><div class="mark" hidden></div></div>') + '</div>';
  }

  function setMetric(el, m) {
    if (!el) return;
    el.classList.toggle('val-warn', m.valueWarn === true);
    el.style.setProperty('--c', m.tone === 'alarm' ? 'var(--red)' : m.tone === 'warn' ? 'var(--amber)' : m.color ?? 'var(--accent)');
    const detail = $('.m-detail', el);
    if (detail) {
      detail.textContent = m.detail ?? '';
      detail.hidden = !m.detail;
    }

    const value = $('.m-val', el);
    if (value) value.textContent = m.text ?? short(m.value, m.unit);
    const fill = $('.fill', el);
    if (fill) fill.style.width = `${(clamp01(m.ratio) * 100).toFixed(1)}%`;
    const mark = $('.mark', el);
    if (mark) {
      mark.hidden = !finite(m.mark);
      if (finite(m.mark)) mark.style.left = `${(clamp01(m.mark) * 100).toFixed(1)}%`;
    }
    el.title = m.title ?? '';
  }

  const chipHtml = c => `<span class="chip ${c.tone ?? 'c-mute'}"${c.title ? ` title="${esc(c.title)}"` : ''}>${c.icon ? `<span class="icon" aria-hidden="true">${c.icon}</span>` : ''}${esc(c.text)}</span>`;

  // ───────── 裝置卡（CPU、GPU、記憶體・儲存） ─────────
  function cpuCard(report, ctx) {
    const cpu = report.devices.find(d => d.kind === 'Cpu');
    const temp = ctx.flat.find(s => s.role === 'CpuTemperature' && s.device.kind === 'Cpu') ?? ctx.flat.find(s => s.role === 'CpuTemperature');
    if (!cpu && !temp) return null;
    const power = ctx.flat.find(s => s.role === 'CpuPower');
    const load = ctx.flat.find(s => s.role === 'CpuLoad');
    const board = ctx.flat.find(s => s.role === 'SystemTemperature');
    const limit = cpu?.powerLimits[0];
    const mode = cpu?.powerModes[0];

    const metrics = [];
    if (power) {
      const lim = limit?.limitWatts;
      const top = Math.max(45, power.max ?? 0, power.value ?? 0, lim ?? 0) * 1.15;
      metrics.push({ key: 'power', label: '封裝功耗', value: power.value, unit: 'W', detail: finite(lim) ? `上限 ${short(lim, 'W')} W` : null, ratio: power.value / top, mark: finite(lim) ? lim / top : null, color: BAR.power });
    }

    if (load) metrics.push({ key: 'load', label: '總負載', value: load.value, unit: '%', ratio: load.value / 100, color: BAR.cpuLoad });
    if (board) metrics.push({ key: 'board', label: '機殼內溫度', value: board.value, unit: '°C', ratio: (board.value - 15) / 45, color: BAR.system, tone: tempTone(board, ctx), title: board.name });

    const chips = [];
    if (limit?.throttling) chips.push({ text: '功耗調節中', tone: 'c-amber', icon: '▲' });
    if (mode?.currentName) chips.push({ text: mode.currentName, tone: mode.managed ? 'c-violet' : 'c-mute', title: mode.name });
    return {
      id: 'cpu', title: shortCpu(cpu?.name ?? 'CPU'), code: 'CPU·01', accent: 't-teal', layout: 'compact', chips,
      gauges: temp ? [gaugeSpec(temp, '封裝溫度', ctx, `CPU 封裝溫度（${temp.name}）`)] : [], metrics,
    };
  }

  function gpuCards(report, ctx) {
    return report.devices.filter(d => d.kind === 'Gpu').map((d, i) => {
      const by = role => d.sensors.find(s => s.role === role);
      const gauges = [['GpuHotSpotTemperature', '熱點'], ['GpuMemoryTemperature', '記憶體接面'], ['GpuCoreTemperature', '核心']]
        .map(([role, label]) => {
          const s = by(role);
          return s ? gaugeSpec(s, label, ctx, `${shortGpu(d.name)} ${label}溫度（${s.name}）`) : null;
        })
        .filter(Boolean);

      const metrics = [];
      const power = d.sensors.find(s => s.kind === 'Power' && /ASIC|Board|板卡/i.test(s.name)) ?? by('GpuPower');
      const limit = d.powerLimits[0];
      if (power) {
        const lim = limit?.limitWatts;
        const top = Math.max(30, power.max ?? 0, power.value ?? 0, lim ?? 0) * 1.1;
        metrics.push({ key: 'power', label: '板卡功耗', value: power.value, unit: 'W', detail: finite(lim) ? `上限 ${short(lim, 'W')} W` : null, ratio: power.value / top, mark: finite(lim) ? lim / top : null, color: BAR.power, title: power.name });
      }

      const load = by('GpuLoad');
      if (load) metrics.push({ key: 'load', label: '核心負載', value: load.value, unit: '%', ratio: load.value / 100, color: BAR.core });
      const mc = by('GpuMemoryControllerLoad');
      if (mc) metrics.push({ key: 'mc', label: '記憶體控制器', value: mc.value, unit: '%', ratio: mc.value / 100, color: BAR.memCtrl });

      // 顯示記憶體與共用記憶體（和工作管理員的「專用／共用 GPU 記憶體」相同）
      const vram = by('GpuMemoryUsed');
      if (vram) {
        const total = by('GpuMemoryTotal');
        const used = gigabytes(vram);
        const all = gigabytes(total);
        const pct = finite(used) && finite(all) && all > 0 ? used / all * 100 : null;
        metrics.push(total
          ? { key: 'vram', label: '顯示記憶體', value: pct, unit: '%', detail: pct == null ? null : `${short(used, 'GB')} / ${fixed(all, 0)} GB`, ratio: (pct ?? 0) / 100, color: BAR.vram, title: VRAM_TIP }
          : { key: 'vram', label: '顯示記憶體', value: used, unit: 'GB', bar: false, color: BAR.vram, title: VRAM_TIP });
      }

      const shared = by('GpuSharedMemoryUsed');
      if (shared) {
        const limit = by('GpuSharedMemoryTotal');
        const used = gigabytes(shared);
        const cap = gigabytes(limit);
        metrics.push({
          key: 'shared', label: '共用記憶體', value: used, unit: 'GB', detail: finite(cap) ? `上限 ${fixed(cap, 0)} GB` : null,
          ratio: finite(used) && finite(cap) && cap > 0 ? used / cap : 0, bar: !!limit, color: BAR.shared,
          title: SHARED_TIP + (limit ? '' : '驅動沒有提供上限，所以不畫橫條。'),
        });
      }

      const fan = d.fans[0];
      if (fan) {
        const duty = fan.dutyPercent ?? fan.commandedPercent;
        metrics.push({ key: 'fan', label: '風扇', value: duty, unit: '%', detail: finite(fan.rpm) ? `${Math.round(fan.rpm)} RPM` : null, ratio: (duty ?? 0) / 100, color: BAR.duty });
      }

      const chips = [];
      if (limit?.throttling) chips.push({ text: '效能受限：功耗上限', tone: 'c-amber', icon: '▲' });
      return {
        id: `gpu:${d.id}`, title: shortGpu(d.name), code: `GPU·${String(i + 1).padStart(2, '0')}`, accent: 't-cyan',
        layout: gauges.length > 3 ? 'stacked' : 'split', caption: d.detail, chips, gauges, metrics,
      };
    }).filter(c => c.gauges.length || c.metrics.length);
  }

  function memoryCard(report, ctx) {
    const modules = ctx.flat.filter(s => s.role === 'MemoryModuleTemperature');
    const disks = ctx.flat.filter(s => s.role === 'StorageTemperature');
    const memDev = report.devices.find(d => d.kind === 'Memory' && d.sensors.some(s => s.kind === 'Load'));
    if (!modules.length && !disks.length && !memDev) return null;

    const gauges = [
      ...modules.map(s => gaugeSpec(s, s.name, ctx, `記憶體模組 ${s.name}（${s.device.name}）`)),
      ...disks.map(s => gaugeSpec(s, `SSD ${s.device.name.split(/\s+/)[0]}`, ctx, `SSD ${s.device.name}`)),
    ].slice(0, 6);

    const metrics = [];
    const fan = ctx.fans.find(f => (f.coolingRoles ?? []).some(r => r === 'MemoryModuleTemperature' || r === 'StorageTemperature'));
    if (fan) {
      const duty = fan.dutyPercent ?? fan.commandedPercent;
      metrics.push({ key: 'fan', label: fan.name, value: duty, unit: '%', detail: finite(fan.rpm) ? `${Math.round(fan.rpm)} RPM` : null, ratio: (duty ?? 0) / 100, color: BAR.duty });
    }

    if (memDev) {
      const load = memDev.sensors.find(s => s.kind === 'Load');
      const used = memDev.sensors.find(s => /used/i.test(s.name) && s.kind === 'Data');
      const free = memDev.sensors.find(s => /available/i.test(s.name) && s.kind === 'Data');
      const detail = finite(used?.value) && finite(free?.value) ? `${num(used.value, 'GB')} / ${num(used.value + free.value, 'GB')} GB` : null;
      metrics.push({ key: 'ram', label: '記憶體使用量', value: load.value, unit: '%', detail, ratio: load.value / 100, color: BAR.memory });
    }

    const storage = report.devices.filter(d => d.kind === 'Storage');
    const rate = suffix => storage.map(d => d.sensors.find(s => s.id.endsWith(suffix))?.value).filter(finite);
    const reads = rate('/disk/read-rate');
    const writes = rate('/disk/write-rate');
    if (reads.length || writes.length) {
      const sum = list => list.reduce((a, b) => a + b, 0);
      const busy = rate('/disk/activity');
      metrics.push({
        key: 'io', label: 'SSD 讀寫', value: sum(reads) + sum(writes), unit: 'MB/s',
        detail: busy.length ? `使用率 ${Math.round(Math.max(...busy))}%` : null,
        ratio: busy.length ? Math.max(...busy) / 100 : 0, color: BAR.storage,
        title: `讀取 ${val(sum(reads), 'MB/s')}・寫入 ${val(sum(writes), 'MB/s')}；橫條是最忙那顆 SSD 的使用率（活動時間）`,
      });
    }

    const chips = [];
    const hottest = Math.max(...modules.map(s => s.value).filter(finite));
    if (hottest >= 80) chips.push({ text: '即將降頻', tone: 'c-red', icon: '■' });
    else if (hottest >= 75) chips.push({ text: '溫度偏高', tone: 'c-amber', icon: '▲' });
    if (fan) chips.push({ text: `${MODE[fan.mode] ?? fan.mode}${fan.profile ? `・${PROFILE[fan.profile] ?? fan.profile}` : ''}`, tone: fan.mode === 'Smart' ? 'c-teal' : 'c-mute', title: fan.name });
    const caption = [modules.length ? `${modules.length} 條模組` : null, disks.length ? `${disks.length} 顆 SSD` : null].filter(Boolean).join(' · ');
    return { id: 'mem', title: '記憶體・儲存', code: 'RAM·SSD', accent: 't-violet', layout: gauges.length >= 4 ? 'stacked' : 'split', caption, chips, gauges, metrics };
  }

  // UPS：負載（附瓦數）與輸入、輸出、電池電壓
  function upsCard(report) {
    const d = report.devices.find(x => x.kind === 'Ups');
    if (!d) return null;
    const by = role => d.sensors.find(s => s.role === role);
    const metrics = [];
    const load = by('UpsLoad');
    const watts = by('UpsPower')?.value;
    if (load) metrics.push({ key: 'load', label: '負載', value: load.value, unit: '%', detail: finite(watts) ? `${Math.round(watts)} W` : null, ratio: load.value / 100, color: BAR.power, title: '接在 UPS 供電插座上所有設備的總和，由 UPS 自己量測' });
    const other = by('UpsOtherPower');
    if (other) metrics.push({ key: 'other', label: '主機與其他（估）', unit: 'W', text: finite(other.value) ? fixed(other.value, 0) : '—', bar: false, color: BAR.power, title: '由 UPS 總功率扣掉外接電源估算（電源效率以 90% 計，取 30 秒平均），包含主機、螢幕等所有插在 UPS 上的其他設備' });
    const charge = by('UpsCharge')?.value;
    const low = by('UpsLowTransfer')?.value;
    const high = by('UpsHighTransfer')?.value;
    const input = by('UpsInputVoltage')?.value;
    // 離界限不到 5 V 就提醒，與 PowerEventLog 相同
    const near = !finite(input) ? 0 : finite(low) && input <= low + 5 ? -1 : finite(high) && input >= high - 5 ? 1 : 0;
    const range = finite(low) && finite(high) ? `範圍 ${Math.round(low)}–${Math.round(high)}` : null;
    for (const [role, label, d1] of [['UpsInputVoltage', '輸入電壓', 0], ['UpsOutputVoltage', '輸出電壓', 0], ['UpsBatteryVoltage', '電池電壓', 1]]) {
      const s = by(role);
      if (s) metrics.push({ key: role, label, unit: 'V', text: finite(s.value) ? fixed(s.value, d1) : '—', detail: role === 'UpsInputVoltage' ? range : role === 'UpsBatteryVoltage' && finite(charge) ? `${Math.round(charge)}%` : null, bar: false, color: BAR.core, valueWarn: role === 'UpsInputVoltage' && near !== 0, title: role === 'UpsInputVoltage' && range ? '市電電壓。旁邊是 UPS 設定的範圍，超出時會改用電池供電' : null });
    }

    const chips = [];
    const ac = by('UpsAcPresent')?.value;
    const minutes = by('UpsRuntime')?.value;
    const left = finite(minutes) ? `約 ${Math.round(minutes)} 分鐘` : null;
    if (by('UpsOverload')?.value >= 0.5) chips.push({ text: '過載', tone: 'c-red', icon: '■', title: '負載超過 UPS 的容量，UPS 可能直接斷電' });
    if (!(ac < 0.5)) {
      const avr = by('UpsAvr')?.value;
      if (near) chips.push({ text: near < 0 ? '市電電壓偏低' : '市電電壓偏高', tone: 'c-amber', icon: '▲', title: '市電接近 UPS 的允許範圍，超出時會改用電池供電' });
      if (avr >= 0.5) chips.push({ text: avr >= 1.5 ? '升壓中' : '降壓中', tone: 'c-amber', icon: '▲', title: 'UPS 正在調節市電電壓，沒有使用電池' });
    }
    if (finite(ac)) {
      chips.push(ac >= 0.5
        ? { text: '市電供電', tone: 'c-teal', title: left ? `以目前負載估計，停電後可撐${left}` : null }
        : { text: left ? `電池供電中 · 剩${left}` : '電池供電中', tone: 'c-red', icon: '■', title: '市電中斷，UPS 正在用電池供電' });
    }

    return { id: 'ups', title: d.name, code: 'UPS', accent: 't-amber', layout: 'stacked', caption: d.detail, chips, gauges: [], metrics, extra: powerEventsHtml(report.powerEvents) };
  }

  // 供電異常紀錄：直接列出最近 3 筆，其餘收合。舊版 FanCenter 沒有這個欄位，就不顯示
  function powerEventsHtml(events) {
    if (!Array.isArray(events)) return '';
    const row = e => `<li class="${e.endUtc ? '' : 'open'}"><time>${esc(fmtDateTime.format(new Date(e.startUtc)))}</time><b>${esc(e.title)}</b><span>${esc(e.duration)}${e.extreme ? `，${esc(e.extreme)}` : ''}</span></li>`;
    const list = items => `<ul>${items.map(row).join('')}</ul>`;
    return '<h3>供電異常紀錄</h3>'
      + (events.length ? list(events.slice(0, 3)) : '<p>尚無紀錄</p>')
      + (events.length > 3 ? `<details><summary>較早的 ${events.length - 3} 筆</summary>${list(events.slice(3))}</details>` : '');
  }

  // 外接顯示卡的電源供應器：由顯示卡各供電輸入推算
  function psuCard(report) {
    const d = report.devices.find(x => x.sensors.some(s => s.role === 'PsuPower'));
    if (!d) return null;
    const by = role => d.sensors.find(s => s.role === role);
    const tip = '電源沒有資料線接到電腦，這是由顯示卡各供電輸入加總的 12V 輸出，不含電源本身的轉換損耗';
    const watts = by('PsuPower').value;
    const load = by('PsuLoad');
    const volts = by('PsuVoltage');
    const amps = by('PsuCurrent');
    const metrics = [load
      ? { key: 'load', label: '負載', value: load.value, unit: '%', detail: finite(watts) ? `${Math.round(watts)} W` : null, ratio: load.value / 100, color: BAR.power, title: tip }
      : { key: 'power', label: '輸出功率', unit: 'W', text: finite(watts) ? fixed(watts, 0) : '—', bar: false, color: BAR.power, title: tip }];
    if (volts) metrics.push({ key: 'volts', label: '12V 電壓', unit: 'V', text: finite(volts.value) ? fixed(volts.value, 2) : '—', detail: finite(volts.min) ? `最低 ${fixed(volts.min, 2)}` : null, bar: false, color: BAR.core, title: '各路供電輸入中最低的電壓，在顯示卡端量到，已包含線材的壓降。ATX 規格是 11.4–12.6 V' });
    if (amps) metrics.push({ key: 'amps', label: '12V 電流', unit: 'A', text: finite(amps.value) ? fixed(amps.value, 1) : '—', bar: false, color: BAR.core });

    // 門檻與 ExternalPsuProvider 相同
    const v = volts?.value;
    const chips = !finite(v) ? []
      : v < 11.4 ? [{ text: '電壓低於規格', tone: 'c-red', icon: '■' }]
      : v < 11.6 ? [{ text: '電壓偏低', tone: 'c-amber', icon: '▲' }]
      : [{ text: '電壓正常', tone: 'c-teal' }];
    return { id: 'psu', title: d.name, code: 'PSU', accent: 't-amber', layout: 'stacked', caption: d.detail, chips, gauges: [], metrics };
  }

  function cardHtml(c) {
    const parts = [];
    if (c.gauges.length) parts.push('<div class="gauges"></div>');
    if (c.layout === 'split') parts.push('<div class="divider"></div>');
    if (c.metrics.length) parts.push(`<div class="metrics">${c.metrics.map(metricHtml).join('')}</div>`);
    return `<section class="hud card ${c.accent}" aria-label="${esc(c.title)}">`
      + `<div class="hud-head"><span class="bar"></span><h2>${esc(c.title)}</h2><span class="code">${esc(c.code)}</span><div class="right"></div></div>`
      + `<div class="device-body ${c.layout}">${parts.join('')}</div><div class="power-events" hidden></div></section>`;
  }

  function renderCards(host, cards, store) {
    for (const c of cards) {
      if (!c.gauges.length || !c.metrics.length) c.layout = 'stacked';
    }

    // 單位與有沒有橫條寫在結構裡，改變時也要重建
    const key = JSON.stringify(cards.map(c => [c.id, c.title, c.code, c.layout, c.gauges.map(g => [g.key, g.label]), c.metrics.map(m => [m.key, m.label, m.unit, m.bar !== false])]));
    if (key !== store.key) {
      store.key = key;
      host.innerHTML = cards.map(cardHtml).join('');
      store.refs = cards.map((c, i) => {
        const root = host.children[i];
        const slot = $('.gauges', root);
        const gauges = c.gauges.map(() => {
          const g = createGauge();
          slot.appendChild(g.el);
          return g;
        });
        return { root, gauges, right: $('.hud-head .right', root), metrics: [...root.querySelectorAll('.metric')], extra: $('.power-events', root), extraHtml: '', rightHtml: null };
      });
    }

    cards.forEach((c, i) => {
      const ref = store.refs[i];
      const right = (c.caption ? `<span class="caption" title="${esc(c.caption)}">${esc(c.caption)}</span>` : '') + c.chips.map(chipHtml).join('');
      if (right !== ref.rightHtml) {
        ref.rightHtml = right;
        ref.right.innerHTML = right;
      }

      const extra = c.extra ?? '';
      if (extra !== ref.extraHtml) {
        const open = $('details', ref.extra)?.open === true;
        ref.extraHtml = extra;
        ref.extra.innerHTML = extra;
        ref.extra.hidden = !extra;
        const more = $('details', ref.extra);
        if (more) more.open = open;
      }

      c.gauges.forEach((g, j) => updateGauge(ref.gauges[j], g));
      c.metrics.forEach((m, j) => setMetric(ref.metrics[j], m));
    });
  }

  // ───────── 風扇 ─────────
  function renderFans(ctx) {
    const fans = ctx.fans;
    $('#fan-panel').hidden = fans.length === 0;
    $('#fan-code').textContent = `FAN × ${fans.length}`;
    const key = JSON.stringify(fans.map(f => [f.id, f.name]));
    if (key !== ui.fanKey) {
      ui.fanKey = key;
      const grid = $('#fan-grid');
      grid.innerHTML = '';
      grid.classList.toggle('roomy', fans.length <= 3);
      ui.fanTiles = fans.map(f => {
        const tile = document.createElement('div');
        tile.className = 'fan-tile';
        const sp = createSpinner();
        tile.appendChild(sp.root);
        const info = document.createElement('div');
        info.style.minWidth = '0';
        info.innerHTML = `<div class="fan-name-row"><span class="fan-name" title="${esc(f.name)}">${esc(f.name)}</span><span class="chip" data-f="mode"></span></div>`
          + '<div class="fan-sub" data-f="sub"></div>'
          + '<div class="fan-nums"><span class="big" data-f="duty"></span><span class="rpm" data-f="rpm"></span><span class="aside" data-f="aside"></span></div>'
          + '<div class="fan-flags" data-f="flags"></div><div class="fan-error" data-f="err" hidden></div>';
        tile.appendChild(info);
        grid.appendChild(tile);
        const q = k => info.querySelector(`[data-f="${k}"]`);
        return { tile, sp, mode: q('mode'), sub: q('sub'), duty: q('duty'), rpm: q('rpm'), aside: q('aside'), flags: q('flags'), err: q('err') };
      });
      ui.spinners = ui.fanTiles.map(t => t.sp);
    }

    fans.forEach((f, i) => {
      const t = ui.fanTiles[i];
      const duty = f.dutyPercent ?? f.commandedPercent;
      t.tile.classList.toggle('hot', f.emergency);
      t.tile.setAttribute('aria-label', `${f.name}：轉速 ${pct(duty)}${finite(f.rpm) ? `，${Math.round(f.rpm)} RPM` : ''}`);
      t.mode.textContent = `${MODE[f.mode] ?? f.mode}${f.profile ? `・${PROFILE[f.profile] ?? f.profile}` : ''}`;
      t.mode.className = `chip ${f.mode === 'Smart' ? 'c-teal' : f.mode === 'Auto' ? 'c-mute' : 'c-cyan'}`;
      t.sub.textContent = f.status ? f.status.split(' · ')[0] : f.controlled ? '軟體控制中' : '由硬體自動控制';
      t.sub.title = f.status ?? '';
      t.duty.innerHTML = finite(duty) ? `${Math.round(duty)}<small>%</small>` : '—';
      t.rpm.innerHTML = finite(f.rpm) ? `${Math.round(f.rpm)}<small>RPM</small>` : '';
      const aside = [];
      if (finite(f.commandedPercent) && finite(f.dutyPercent) && Math.abs(f.commandedPercent - f.dutyPercent) >= 0.5) aside.push(`指令 ${pct(f.commandedPercent)}`);
      if (finite(f.demandPercent)) aside.push(`需求 ${pct(f.demandPercent)}`);
      t.aside.textContent = aside.join(' · ');
      const flags = [];
      if (f.emergency) flags.push({ text: '緊急全速', tone: 'c-red', icon: '■' });
      if (f.following) flags.push({ text: '同步跟隨', tone: 'c-cyan' });
      if (!f.canControl) flags.push({ text: '僅監控', tone: 'c-mute', title: f.readOnlyReason });
      else if (!f.controlled && f.mode !== 'Auto') flags.push({ text: '交還硬體', tone: 'c-mute' });
      t.flags.innerHTML = flags.map(chipHtml).join('');
      t.err.hidden = !f.error;
      t.err.textContent = f.error ?? '';
      updateSpinner(t.sp, f);
    });

    // 智慧控溫的溫度條件明細（收合）
    const withConstraints = fans.filter(f => f.smart?.constraints?.length);
    $('#fan-more').hidden = withConstraints.length === 0;
    $('#fan-details').innerHTML = withConstraints.map(f => `<h4>${esc(f.name)}</h4>`
      + '<div class="table-wrap"><table><thead><tr><th>溫度條件</th><th class="num">目前</th><th class="num">預測</th><th class="num">目標</th><th class="num">臨界</th><th class="num">需求</th></tr></thead><tbody>'
      + f.smart.constraints.map(c => `<tr class="${c.governing ? 'governing' : ''}"><td class="name">${esc(c.name)}${c.governing ? ' <span class="chip c-teal">主導</span>' : ''}${c.stale ? ' <span class="chip c-mute">讀不到</span>' : ''}${c.correction >= 0.5 ? ` <span class="chip c-amber" title="實測溫度比學到的模型高，已自動調高預測並降低模型可信度">修正 +${c.correction.toFixed(1)}°C</span>` : ''}</td>`
        + `<td class="num">${val(c.temperature, '°C')}</td><td class="num">${val(c.predicted, '°C')}</td><td class="num">${val(c.target, '°C')}</td><td class="num">${val(c.critical, '°C')}</td><td class="num">${pct(c.demand)}</td></tr>`).join('')
      + '</tbody></table></div>').join('');
  }

  // ───────── 右欄：智慧控溫、警示、功耗 ─────────
  function renderSmart(ctx) {
    const smartFans = ctx.fans.filter(f => f.mode === 'Smart');
    let head;
    let tone;
    let detail;
    if (!ctx.report) {
      head = '—';
      tone = 'c-mute';
      detail = '沒有資料';
    } else if (!smartFans.length) {
      head = '未啟用';
      tone = 'c-mute';
      detail = ctx.fans.some(f => f.canControl) ? '風扇目前由硬體／驅動程式自動控制' : '沒有偵測到可由軟體控制的風扇';
    } else if (ctx.fans.some(f => f.emergency)) {
      head = '臨界保護';
      tone = 'c-red';
      detail = '溫度達臨界值，相關風扇已全速運轉';
    } else {
      head = '運作中';
      tone = 'c-teal';
      const controlled = smartFans.filter(f => f.controlled).length;
      const profiles = [...new Set(smartFans.map(f => PROFILE[f.profile] ?? f.profile))].join('／');
      const throttling = ctx.limits.some(p => p.throttling);
      detail = `${controlled} / ${smartFans.length} 個風扇 · ${profiles}模式${throttling ? ' · 功耗調節中' : ''}`;
    }

    $('#smart-icon').className = `smart-icon ${tone}`;
    const h = $('#smart-head');
    h.textContent = head;
    h.className = `smart-head ${tone}`;
    $('#smart-detail').textContent = detail;
    const chip = $('#smart-chip');
    chip.hidden = !ctx.report;
    chip.className = `chip smart-chip ${tone}`;
    chip.textContent = `智慧控溫 ${head}`;

    for (const span of $('#profiles').children) {
      const on = smartFans.some(f => f.profile === span.dataset.p);
      span.classList.toggle('on', on);
      if (on) span.setAttribute('aria-current', 'true');
      else span.removeAttribute('aria-current');
    }

    $('#smart-power').hidden = ctx.limits.length === 0;
    const smartPower = ctx.limits.some(p => p.mode === 'Smart');
    $('#smart-power-toggle').classList.toggle('on', smartPower);
    $('#smart-power-text').textContent = `智慧功耗調節：${smartPower ? '開啟' : '關閉'}`;

    $('#decisions').innerHTML = smartFans.length ? smartFans.map(f => {
      const cs = f.smart?.constraints ?? [];
      const gov = cs.find(c => c.governing) ?? cs.filter(c => !c.stale).sort((a, b) => (b.demand ?? 0) - (a.demand ?? 0))[0];
      const rowTone = f.emergency ? 'c-red' : gov && gov.temperature > gov.target + 1 ? 'c-amber' : 'c-teal';
      const note = f.emergency ? '臨界保護'
        : f.smart?.saturated ? '已達轉速上限'
        : gov?.correction >= 0.5 ? `模型修正 +${gov.correction.toFixed(1)}°C`
        : !gov || gov.modelSamples === 0 ? '先驗模型'
        : gov.modelConfidence < 0.05 ? '模型學習中'
        : `模型 ${Math.round(gov.modelConfidence * 100)}%`;
      return `<div class="row-card ${rowTone}"><div style="min-width:0"><div class="title">${esc(f.name)}</div><div class="caption">${esc(gov?.name ?? '—')} · ${esc(note)}</div></div>`
        + `<div class="right"><div class="big">${short(gov?.temperature, '°C')}<small>°C</small></div><div class="caption">目標 ${finite(gov?.target) ? Math.round(gov.target) : '—'} · 需求 ${pct(f.demandPercent ?? f.smart?.demand)}</div></div></div>`;
    }).join('') : '<p class="note">啟用智慧控溫後，這裡會即時顯示每個風扇正由哪個溫度主導、需求轉速多少。</p>';
  }

  function renderAlerts(report) {
    const alerts = report?.alerts ?? [];
    $('#alerts-panel').classList.toggle('t-red', alerts.some(a => a.severity === 'Critical'));
    $('#alerts').innerHTML = !report ? '<p class="note">沒有資料</p>'
      : alerts.length ? alerts.map(a => {
        const [tone, icon, label] = SEVERITY[a.severity] ?? SEVERITY.Info;
        return `<div class="row-card stack ${tone}"><div class="title toned"><span aria-hidden="true">${icon}</span> ${label}・${esc(a.title)}</div><p class="msg">${esc(a.message)}</p></div>`;
      }).join('')
      : '<div class="all-clear"><span class="check" aria-hidden="true">✓</span><div><strong>系統正常</strong><span class="muted small">沒有過熱、降頻或控制錯誤</span></div></div>';
  }

  function renderPower(report) {
    const devices = report?.devices ?? [];
    const limits = devices.flatMap(d => d.powerLimits);
    const modes = devices.flatMap(d => d.powerModes);
    $('#power-panel').hidden = !limits.length && !modes.length;
    const key = JSON.stringify([limits.map(p => [p.id, p.name]), modes.map(m => [m.id, m.name])]);
    if (key !== ui.powerKey) {
      ui.powerKey = key;
      const box = $('#power');
      box.innerHTML = limits.map(p => `<div class="power-block"><div class="power-title"><span>${esc(p.name)}</span><span class="chip" data-k="mode"></span>`
          + '<span class="chip c-amber" data-k="thr" hidden><span class="icon" aria-hidden="true">▲</span>正在降低功耗上限</span></div>'
          + '<div class="power-nums"><span class="big"><span data-k="draw"></span><small>W</small></span><span class="aside" data-k="aside"></span></div>'
          + '<div class="metric"><div class="gbar thick" aria-hidden="true"><div class="fill"></div><div class="mark" hidden></div></div></div>'
          + '<p class="note" data-k="note"></p><p class="fan-error" data-k="err" hidden></p></div>').join('')
        + modes.map(m => `<div class="power-block"><div class="power-title"><span>${esc(m.name)}</span><span class="chip" data-k="managed"></span></div>`
          + '<div class="mode-value" data-k="cur"></div><p class="note" data-k="pending"></p><p class="fan-error" data-k="err" hidden></p></div>').join('');
      ui.power = [...box.children];
    }

    limits.forEach((p, i) => {
      const el = ui.power[i];
      const q = k => el.querySelector(`[data-k="${k}"]`);
      const mode = q('mode');
      mode.textContent = LIMIT_MODE[p.mode] ?? p.mode;
      mode.className = `chip ${p.mode === 'Smart' ? 'c-teal' : p.mode === 'Manual' ? 'c-cyan' : 'c-mute'}`;
      q('thr').hidden = !p.throttling;
      q('draw').textContent = short(p.drawWatts, 'W');
      const range = finite(p.minWatts) && finite(p.maxWatts) ? `可調 ${short(p.minWatts, 'W')}–${short(p.maxWatts, 'W')} W` : null;
      q('aside').textContent = [`上限 ${finite(p.limitWatts) ? `${short(p.limitWatts, 'W')} W` : '—'}`, range].filter(Boolean).join(' · ');
      const top = finite(p.maxWatts) ? p.maxWatts : Math.max(p.limitWatts ?? 0, p.drawWatts ?? 0) * 1.2 || 1;
      setMetric($('.metric', el), { ratio: (p.drawWatts ?? 0) / top, mark: finite(p.limitWatts) ? p.limitWatts / top : null, color: BAR.power, text: '' });
      q('note').textContent = [p.status, p.governingName ? `依據：${p.governingName}` : null, p.owned ? '軟體管理中' : null].filter(Boolean).join(' · ');
      q('err').hidden = !p.error;
      q('err').textContent = p.error ?? '';
    });

    modes.forEach((m, i) => {
      const el = ui.power[limits.length + i];
      const q = k => el.querySelector(`[data-k="${k}"]`);
      const managed = q('managed');
      managed.textContent = m.managed ? '軟體管理中' : '不管理';
      managed.className = `chip ${m.managed ? 'c-violet' : 'c-mute'}`;
      q('cur').textContent = m.currentName ?? '—';
      q('pending').textContent = m.desiredName && m.desiredKey !== m.currentKey ? `設定為 ${m.desiredName}，尚未套用` : '';
      q('err').hidden = !m.error;
      q('err').textContent = m.error ?? '';
    });
  }

  // ───────── 畫面 ─────────
  function render() {
    const report = state.status.report;
    const flat = flatten(report);
    const ctx = context(report, flat);
    renderTop();
    renderCards($('#gpu-host'), report ? gpuCards(report, ctx) : [], ui.gpu);
    renderCards($('#cpu-host'), report ? [cpuCard(report, ctx)].filter(Boolean) : [], ui.cpu);
    renderCards($('#mem-host'), report ? [memoryCard(report, ctx)].filter(Boolean) : [], ui.mem);
    renderCards($('#ups-host'), report ? [upsCard(report), psuCard(report)].filter(Boolean) : [], ui.ups);
    renderFans(ctx);
    const hasCpu = $('#cpu-host').childElementCount > 0;
    const hasFans = !$('#fan-panel').hidden;
    $('#duo').hidden = !hasCpu && !hasFans;
    $('#duo').classList.toggle('single', !hasCpu || !hasFans);
    renderSmart(ctx);
    renderAlerts(report);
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
    tickClock();
    $('#footer').textContent = `FanCenter 狀態網頁 ${state.status.web.version} · 只讀取狀態，不能變更任何設定`;
  }

  function hostState() {
    if (state.error) return ['c-red', '■', '連不上狀態網頁', 'LOST'];
    const s = state.status;
    if (!s) return ['c-mute', '●', '載入中', 'SYNC'];
    const fc = s.fanCenter;
    if (fc.state === 'unreachable') return ['c-red', '■', 'FanCenter 未回應', 'LOST'];
    if (fc.state === 'waiting') return ['c-mute', '●', '等待資料', 'SYNC'];
    if (fc.state === 'starting') return ['c-mute', '●', 'FanCenter 啟動中', 'SYNC'];
    if (fc.state === 'stalled') return ['c-amber', '◆', '資料停止更新', 'STALLED'];
    const alerts = s.report?.alerts ?? [];
    const critical = alerts.filter(a => a.severity === 'Critical').length;
    const warning = alerts.filter(a => a.severity === 'Warning').length;
    if (critical) return ['c-red', '■', `嚴重警示 ${critical} 項`, 'STABLE'];
    if (warning) return ['c-amber', '▲', `警示 ${warning} 項`, 'STABLE'];
    return ['c-teal', '●', '連線正常', 'STABLE'];
  }

  function renderTop() {
    const [tone, icon, text, link] = hostState();
    const chip = $('#host-state');
    chip.className = `chip state ${tone}`;
    chip.innerHTML = `<span class="icon" aria-hidden="true">${icon}</span>${esc(text)}`;

    // 英文小標籤的狀態列（夜城風格才顯示）：內容和上面的中文標籤相同來源，所以對螢幕閱讀器隱藏
    const devices = state.status?.report?.devices ?? [];
    const alertCount = state.status?.report?.alerts?.length ?? 0;
    $('#hudline-link').className = link === 'STABLE' ? 'c-teal' : tone; // 有警示時連線仍然正常，警示的顏色只給 ALERT
    $('#hudline-alert').className = tone;
    $('#hudline-link').lastChild.textContent = `LINK: ${link}`;
    $('#hudline-alert').hidden = alertCount === 0;
    $('#hudline-alert').textContent = `ALERT:${String(alertCount).padStart(2, '0')}`;
    $('#hudline-dev').textContent = `DEV:${String(devices.length).padStart(2, '0')}`;
    $('#hudline-fan').textContent = `FAN:${String(devices.reduce((n, d) => n + d.fans.length, 0)).padStart(2, '0')}`;

    const s = state.status;
    const banner = $('#banner');
    if (!s) {
      banner.hidden = true;
      return;
    }

    const report = s.report;
    $('#title').textContent = s.web.title;
    document.title = `${s.web.title} · FanCenter 狀態`;
    $('#sim-chip').hidden = !report?.app?.simulated;
    const board = report?.devices.find(d => d.kind === 'Motherboard' || d.kind === 'Laptop');
    const cpu = report?.devices.find(d => d.kind === 'Cpu');
    $('#subtitle').textContent = [board?.name, cpu ? shortCpu(cpu.name) : null].filter(Boolean).join(' · ');

    const now = ms(s.web.nowUtc);
    const parts = [];
    const reportTime = ms(s.fanCenter.reportTimeUtc);
    if (Number.isFinite(reportTime)) parts.push(`資料時間 ${fmtTimeSec.format(reportTime)}（${duration(now - reportTime)}前）`);
    const boot = ms(s.web.bootUtc);
    parts.push(`開機 ${fmtDateTime.format(boot)}（已運作 ${duration(now - boot)}）`);
    if (report?.app) parts.push(`FanCenter ${report.app.version.split('+')[0]}，已執行 ${duration(now - ms(report.app.startedUtc))}`);
    $('#meta').innerHTML = parts.map(p => `<span>${esc(p)}</span>`).join('');
    const note = [fmtDate.format(now)];
    if (finite(report?.tickMilliseconds)) note.push(`控制週期耗時 ${num(report.tickMilliseconds, 'ms')} ms`);
    $('#clock-note').textContent = note.join(' · ');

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
      banner.className = `banner${critical ? '' : ' b-serious'}`;
      banner.innerHTML = `<strong><span aria-hidden="true">${critical ? '■' : '◆'}</span> ${message}</strong>`;
    }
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
        return `<details class="device" data-device="${esc(d.id)}"${open}><summary><strong>${esc(d.name)}</strong><span class="chip c-mute">${esc(KIND[d.kind] ?? d.kind)}</span>`
          + `<span class="count">${sensors.length} 個感測器</span></summary>`
          + (d.detail ? `<p class="detail">${esc(d.detail)}</p>` : '')
          + '<div class="table-wrap"><table><thead><tr><th>名稱</th><th class="num">目前</th><th class="num">最低</th><th class="num">最高</th><th>角色</th><th>來源</th></tr></thead><tbody>'
          + sensorRows(sensors, false) + '</tbody></table></div></details>';
      }).join('');
      $('#sensors').innerHTML = html || '<p class="note">沒有符合的感測器</p>';

      const volts = flat.filter(s => s.kind === 'Voltage' || s.kind === 'Current');
      $('#voltage-panel').hidden = volts.length === 0;
      $('.below').classList.toggle('split', volts.length > 0);
      $('#voltages').innerHTML = volts.length
        ? '<div class="table-wrap"><table><thead><tr><th>名稱</th><th class="num">目前</th><th class="num">最低</th><th class="num">最高</th></tr></thead><tbody>'
          + groupedRows(volts) + '</tbody></table></div><p class="table-note">最低／最高是 FanCenter 這次啟動後的紀錄。</p>'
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

  // 溫度條件明細預設展開；記住使用者的選擇
  $('#fan-more').open = localStorage.getItem('fcw-fan-more') !== '0';
  $('#fan-more').addEventListener('toggle', e => localStorage.setItem('fcw-fan-more', e.target.open ? '1' : '0'));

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

  // ───────── 趨勢圖（一張圖一個 Y 軸；寬畫面線尾標名稱；滑過看數值；可切換表格） ─────────
  function renderRangeButtons() {
    for (const b of document.querySelectorAll('#ranges button')) {
      b.setAttribute('aria-pressed', String(Number(b.dataset.seconds) === state.range));
      b.setAttribute('aria-label', `最近 ${RANGE_TEXT[b.dataset.seconds]}`);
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
      root.innerHTML = `<div class="chart-head"><h3>${esc(spec.title)}<span class="unit">${esc(spec.unit)}</span></h3><button type="button" aria-pressed="false">表格</button></div>`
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
      const items = spec.series.map(s => `<span class="item"><span class="key" style="background:${s.color};box-shadow:0 0 6px ${s.color}"></span>${esc(s.name)} <span class="val">${specVal(currentValue(s.id, report, flat), spec)}</span></span>`);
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
    svg('rect', { x: m.l, y: m.t - 4, width: pw + 6, height: ph + 8 }, clip);

    // 格線與座標
    for (const v of scale.ticks) {
      const y = Y(v);
      svg('line', { x1: m.l, x2: m.l + pw, y1: y, y2: y, stroke: 'currentColor' }, root).style.stroke = v === scale.lo ? 'var(--line-2)' : 'var(--grid)';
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
      path.style.stroke = 'var(--dim)';
    }

    // 線條：底下一層半透明粗線當光暈；最新一點畫發光的端點
    for (const s of series) {
      if (!s.pts.length) continue;
      const d = pathOf(s.pts);
      const glow = svg('path', { d, fill: 'none', 'stroke-width': 6, 'stroke-linejoin': 'round', 'stroke-linecap': 'round', opacity: 0.16 }, plot);
      glow.style.stroke = s.color;
      const path = svg('path', { d, fill: 'none', 'stroke-width': 2, 'stroke-linejoin': 'round', 'stroke-linecap': 'round' }, plot);
      path.style.stroke = s.color;
      const last = s.pts[s.pts.length - 1];
      if (t1 - last.t <= gap) {
        const halo = svg('circle', { cx: X(last.t), cy: Y(last.v), r: 6, opacity: 0.25 }, plot);
        halo.style.fill = s.color;
        const dot = svg('circle', { cx: X(last.t), cy: Y(last.v), r: 3 }, plot);
        dot.style.fill = s.color;
      }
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
        const lx = m.l + pw + 12;
        if (Math.abs(l.y - l.y0) > 2 || l.x < m.l + pw - 4) {
          const leader = svg('path', { d: `M${(l.x + 7).toFixed(1)} ${l.y0.toFixed(1)}L${lx - 3} ${l.y.toFixed(1)}`, fill: 'none', 'stroke-width': 1 }, root);
          leader.style.stroke = 'var(--line-2)';
        }

        const text = svg('text', { x: lx, y: l.y + 4, class: 'end-label' }, root);
        text.textContent = fitText(l.name, m.r - 12);
        if (text.textContent !== l.name) svg('title', {}, text).textContent = l.name;
      }
    }

    // 滑過：十字線找最近的時間點
    const base = [...series, ...refs].reduce((a, b) => (b.pts.length > a.pts.length ? b : a), { pts: [] }).pts;
    const times = base.map(p => p.t).filter(t => t >= t0);
    const cross = svg('line', { y1: m.t, y2: m.t + ph, 'stroke-width': 1, visibility: 'hidden' }, root);
    cross.style.stroke = 'var(--dim)';
    const dots = series.map(s => {
      const dot = svg('circle', { r: 4, 'stroke-width': 2, visibility: 'hidden' }, root);
      dot.style.fill = s.color;
      dot.style.stroke = 'var(--inset)';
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
      frame.table.innerHTML = '<p class="table-note">還沒有資料</p>';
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
      + `<p class="table-note">${model.minute ? '每分鐘平均' : '原始讀數'}，由新到舊，最多 30 列（平均分布在整個範圍）。</p>`;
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
    setStatus(s);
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

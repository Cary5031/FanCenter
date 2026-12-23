'use strict';

// 視覺風格：在畫面出現前套用上次選的風格（所以這個檔案不能 defer），並提供風格選單。
// 新增風格：在 THEMES 加一筆、寫一個 theme-<id>.css（:root[data-theme="<id>"]）、在 index.html 引用、加進 IndexPage.Assets。
(() => {
  const THEMES = [
    { id: 'hud', name: '深空 HUD', color: '#05080f' },
    { id: 'night', name: '夜城', color: '#0a0a12', particles: ['#00f0ff', '#fcee0a', '#ff2a6d'] },
  ];
  const KEY = 'fcw-theme';
  const root = document.documentElement;
  const find = id => THEMES.find(t => t.id === id) ?? THEMES[0];
  let current = THEMES[0];
  let field = null;

  function saved() {
    try {
      return localStorage.getItem(KEY);
    } catch {
      return null;
    }
  }

  function apply(theme) {
    current = theme;
    root.dataset.theme = theme.id;
    document.querySelector('meta[name="theme-color"]')?.setAttribute('content', theme.color);
    for (const select of document.querySelectorAll('select[data-theme-select]')) select.value = theme.id;
    field?.update();
  }

  apply(find(saved()));

  // 其他分頁換了風格，這個分頁跟著換
  addEventListener('storage', e => {
    if (e.key === KEY) apply(find(e.newValue));
  });

  document.addEventListener('DOMContentLoaded', () => {
    for (const select of document.querySelectorAll('select[data-theme-select]')) {
      for (const t of THEMES) select.add(new Option(t.name, t.id));
      select.addEventListener('change', () => {
        try {
          localStorage.setItem(KEY, select.value);
        } catch {
          // 瀏覽器不允許儲存時，只在這次瀏覽有效
        }

        apply(find(select.value));
      });
    }

    const canvas = document.querySelector('#backdrop canvas');
    if (canvas) field = createField(canvas);
    apply(current);
  });

  // ───────── 星座粒子連線：緩慢漂移、鄰近的粒子以細線相連 ─────────
  // 約 30 fps；分頁在背景時瀏覽器會停掉 requestAnimationFrame；系統要求減少動態時只畫一張靜止的畫面。
  function createField(canvas) {
    const LINK = 120; // 連線距離（px）
    const SPEED = 7; // 每軸最快速度（px／秒）
    const FRAME = 1000 / 30;
    const ctx = canvas.getContext('2d');
    const reduced = matchMedia('(prefers-reduced-motion: reduce)');
    let width = 0;
    let height = 0;
    let dots = [];
    let frame = 0;
    let last = 0;

    function resize() {
      const w = innerWidth;
      const h = innerHeight;
      const ratio = Math.min(devicePixelRatio || 1, 2);
      canvas.width = Math.round(w * ratio);
      canvas.height = Math.round(h * ratio);
      ctx.setTransform(ratio, 0, 0, ratio, 0, 0);

      // 手機捲動時網址列會收起、高度一直變，所以只補足或減少數量，不重新撒點
      const count = Math.min(70, Math.floor((w * h) / 22000));
      const colors = current.particles;
      while (dots.length < count) {
        dots.push({
          x: Math.random() * w,
          y: Math.random() * h,
          vx: (Math.random() - 0.5) * 2 * SPEED,
          vy: (Math.random() - 0.5) * 2 * SPEED,
          color: colors[dots.length % colors.length],
        });
      }

      dots.length = count;
      for (const d of dots) {
        d.x = Math.min(d.x, w);
        d.y = Math.min(d.y, h);
      }

      width = w;
      height = h;
    }

    function move(seconds) {
      for (const d of dots) {
        d.x += d.vx * seconds;
        d.y += d.vy * seconds;
        if (d.x < 0 || d.x > width) {
          d.vx *= -1;
          d.x = Math.max(0, Math.min(width, d.x));
        }

        if (d.y < 0 || d.y > height) {
          d.vy *= -1;
          d.y = Math.max(0, Math.min(height, d.y));
        }
      }
    }

    function draw() {
      ctx.clearRect(0, 0, width, height);
      ctx.lineWidth = 1;
      for (let i = 0; i < dots.length; i++) {
        const a = dots[i];
        ctx.strokeStyle = a.color;
        for (let j = i + 1; j < dots.length; j++) {
          const b = dots[j];
          const distance = Math.hypot(a.x - b.x, a.y - b.y);
          if (distance >= LINK) continue;
          ctx.globalAlpha = 0.28 * (1 - distance / LINK);
          ctx.beginPath();
          ctx.moveTo(a.x, a.y);
          ctx.lineTo(b.x, b.y);
          ctx.stroke();
        }
      }

      ctx.globalAlpha = 0.7;
      for (const d of dots) {
        ctx.fillStyle = d.color;
        ctx.beginPath();
        ctx.arc(d.x, d.y, 1.6, 0, Math.PI * 2);
        ctx.fill();
      }

      ctx.globalAlpha = 1;
    }

    function step(t) {
      frame = requestAnimationFrame(step);
      if (t - last < FRAME - 2) return;
      move(last ? Math.min(0.1, (t - last) / 1000) : 0);
      last = t;
      draw();
    }

    function update() {
      cancelAnimationFrame(frame);
      frame = 0;
      last = 0;
      if (!current.particles) {
        canvas.width = 0; // 不用粒子的風格：釋放畫布記憶體
        return;
      }

      resize();
      draw();
      if (!reduced.matches) frame = requestAnimationFrame(step);
    }

    addEventListener('resize', () => {
      if (!current.particles) return;
      resize();
      draw();
    });
    reduced.addEventListener('change', update);
    return { update };
  }
})();

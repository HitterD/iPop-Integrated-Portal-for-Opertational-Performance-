// Isolated snow crystal backing canvas behind chat messages (mockup v3 crystals.js).
// Zero layout cost, max 24 FPS, static on prefers-reduced-motion, paused when hidden/offscreen/disabled.
(function (root) {
  'use strict';

  const TAU = Math.PI * 2;
  const FRAME_PERIOD_MS = 1000 / 24;

  function makeCrystalSprite(kind, size, tilt, dark, dpr) {
    const sprite = document.createElement('canvas');
    sprite.width = sprite.height = Math.ceil((size + 4) * dpr);
    const pen = sprite.getContext('2d');
    pen.translate(sprite.width / 2, sprite.height / 2);
    pen.scale(dpr, dpr);
    pen.rotate(tilt);
    const r = size / 2;
    if (kind === 'dust') {
      pen.fillStyle = dark ? '#ddf4fc' : '#ffffff';
      pen.beginPath();
      pen.arc(0, 0, r, 0, TAU);
      pen.fill();
      return sprite;
    }
    const geometry = new Path2D();
    function seg(a, x, y, u, v) {
      const c = Math.cos(a) * r, s = Math.sin(a) * r;
      geometry.moveTo(x * c - y * s, y * c + x * s);
      geometry.lineTo(u * c - v * s, v * c + u * s);
    }
    for (let arm = 0; arm < 6; arm++) {
      const angle = arm * TAU / 6;
      seg(angle, 0, 0, 0, 1);
      if (kind === 'star') {
        seg(angle, 0, .37, .14, .14);
        seg(angle, 0, .37, -.14, .14);
        continue;
      }
      for (const side of [-1, 1]) {
        seg(angle, 0, .58, side * .21, .78);
        if (kind === 'fern') {
          seg(angle, 0, .36, side * .24, .53);
          seg(angle, 0, .79, side * .12, .91);
        }
        if (kind === 'lace') {
          seg(angle, 0, .39, side * .19, .33);
          seg(angle, 0, .83, side * .105, .91);
        }
      }
    }
    pen.lineJoin = pen.lineCap = 'round';
    const weight = kind === 'fern' || kind === 'lace' ? 1.15 : 1.35;
    if (!dark) {
      pen.strokeStyle = 'rgba(65,123,142,.52)';
      pen.lineWidth = weight + 1.5;
      pen.stroke(geometry);
    }
    pen.strokeStyle = dark ? '#d1ecf4' : '#ffffff';
    pen.lineWidth = weight;
    pen.stroke(geometry);
    return sprite;
  }

  function scatterParticles(w, h, dark, dpr) {
    let seed = 145;
    function rand() {
      seed = (Math.imul(1664525, seed) + 1013904223) >>> 0;
      return seed / 4294967296;
    }
    const stock = [
      ['fern', 34, 0], ['lace', 30, .24], ['twig', 23, .31], ['twig', 19, 0],
      ['fern', 29, .43], ['lace', 35, .09], ['star', 12, .1], ['star', 16, .47],
      ['dust', 2, 0], ['dust', 3, 0], ['dust', 4, 0]
    ].map(([kind, size, tilt]) => makeCrystalSprite(kind, size, tilt, dark, dpr));
    const mobile = w < 520;
    const cols = Math.min(8, Math.max(2, Math.round(w / (mobile ? 125 : 163))));
    const rows = Math.min(6, Math.max(2, Math.round(h / 155)));
    const particles = [];
    const add = (idx, x, y, alpha, speed) => particles.push({
      sprite: stock[idx], x, y, alpha, speed,
      sway: 7 + rand() * 13, phase: rand() * TAU, frequency: .34 + rand() * .18
    });
    for (let j = 0; j < rows; j++) {
      for (let i = 0; i < cols; i++) {
        const x = (i + .16 + rand() * .66) * w / cols;
        const y = (j + .1 + rand() * .78) * h / rows;
        const k = i + j * cols;
        const idx = k % 5 === 3 ? 6 + k % 2 : (i * 5 + j * 2 + 1) % 6;
        add(idx, x, y, (dark ? .47 : .68) + rand() * .17, 10 + rand() * 8);
      }
    }
    const dust = Math.min(56, Math.round(w * h / 15500));
    for (let i = 0; i < dust; i++) {
      const idx = rand() > .76 ? 6 + i % 2 : 8 + i % 3;
      add(idx, rand() * w, rand() * h, (dark ? .28 : .54) + rand() * .32, 5 + rand() * 8);
    }
    return particles;
  }

  if (!root || !root.document) return;

  const reduced = root.matchMedia('(prefers-reduced-motion: reduce)');
  const forced = root.matchMedia('(forced-colors: active)');

  let activeCanvas = null;
  let state = null;

  function stop() {
    if (!state) return;
    cancelAnimationFrame(state.rafId);
    state.ro?.disconnect();
    state.io?.disconnect();
    if (state.canvas) {
      const ctx = state.canvas.getContext('2d');
      ctx?.clearRect(0, 0, state.canvas.width, state.canvas.height);
      state.canvas.width = 0;
      state.canvas.height = 0;
      delete state.canvas.dataset.particles;
    }
    state = null;
    activeCanvas = null;
  }

  function startOn(canvas, list) {
    stop();
    const ctx = canvas.getContext('2d', { alpha: true });
    if (!ctx) return;

    const s = state = {
      canvas,
      list,
      particles: [],
      w: 0, h: 0, dpr: 1,
      dark: document.documentElement.dataset.theme === 'dark',
      elapsed: 0, last: 0, due: 0, rafId: 0, visible: true,
      ro: null, io: null,
    };
    activeCanvas = canvas;

    function draw() {
      if (!s.w || !s.h) return;
      ctx.clearRect(0, 0, canvas.width, canvas.height);
      for (const p of s.particles) {
        const x = p.x + p.sway * Math.sin(p.phase + s.elapsed * p.frequency);
        const y = ((p.y + 22 + s.elapsed * p.speed) % (s.h + 44)) - 22;
        ctx.globalAlpha = p.alpha;
        const left = x * s.dpr - p.sprite.width / 2;
        const top = y * s.dpr - p.sprite.height / 2;
        if (reduced.matches) ctx.drawImage(p.sprite, Math.round(left), Math.round(top));
        else ctx.drawImage(p.sprite, left, top);
      }
    }

    function frame(now) {
      if (state !== s) return;
      if (now + .1 >= s.due) {
        if (s.last) s.elapsed += Math.min(now - s.last, 120) * .001;
        s.last = now;
        s.due = Math.max(s.due + FRAME_PERIOD_MS, now + FRAME_PERIOD_MS - 16);
        draw();
      }
      s.rafId = requestAnimationFrame(frame);
    }

    function schedule() {
      cancelAnimationFrame(s.rafId);
      s.rafId = s.last = s.due = 0;
      if (!document.documentElement.classList.contains('theme-xmas')) return;
      if (document.hidden || forced.matches || !s.visible || !s.w || !s.h) return;
      if (!reduced.matches) s.rafId = requestAnimationFrame(frame);
    }

    function resize() {
      if (state !== s) return;
      s.dark = document.documentElement.dataset.theme === 'dark';
      s.w = list.clientWidth;
      s.h = list.clientHeight;
      if (s.w && s.h) {
        const area = s.w * s.h;
        s.dpr = reduced.matches
          ? Math.min(devicePixelRatio || 1, 3, Math.sqrt(8000000 / area))
          : Math.min(devicePixelRatio || 1, 2, Math.sqrt(2600000 / area));
        canvas.width = Math.round(s.w * s.dpr);
        canvas.height = Math.round(s.h * s.dpr);
        canvas.style.top = list.offsetTop + 'px';
        canvas.style.height = s.h + 'px';
        s.particles = scatterParticles(s.w, s.h, s.dark, s.dpr);
        canvas.dataset.particles = String(s.particles.length);
        draw();
      }
      schedule();
    }

    s.resize = resize;
    s.schedule = schedule;
    s.ro = new ResizeObserver(resize);
    s.ro.observe(list);
    s.io = new IntersectionObserver(([entry]) => {
      s.visible = entry.isIntersecting;
      schedule();
    });
    s.io.observe(canvas);
    resize();
  }

  function sync() {
    const active = document.documentElement.classList.contains('theme-xmas');
    const canvas = document.querySelector('.chat-area .conv-chat-flow > canvas.xm-snow');
    const list = document.querySelector('.chat-area .conv-chat-flow > .messages');
    if (!active || !canvas || !list) {
      stop();
      return;
    }
    if (activeCanvas !== canvas || !state || state.list !== list) {
      startOn(canvas, list);
      return;
    }
    const dark = document.documentElement.dataset.theme === 'dark';
    if (state.dark !== dark) state.resize();
    else state.schedule();
  }

  document.addEventListener('visibilitychange', () => state?.schedule());
  reduced.addEventListener('change', () => state?.resize());
  forced.addEventListener('change', () => state?.schedule());

  const mo = new MutationObserver(() => sync());
  mo.observe(document.documentElement, { attributes: true, attributeFilter: ['class', 'data-theme'] });

  root.ipopChristmasSnow = { sync, stop };
})(typeof window !== 'undefined' ? window : null);

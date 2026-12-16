/* Ambient particles, refractive glass and transfer direction. */
(() => {
  'use strict';
  const definitions = document.querySelector('#glass-filter-defs');
  if (!definitions) return;
  const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
  const finePointer = matchMedia('(hover: hover) and (pointer: fine)');
  const svgNS = 'http://www.w3.org/2000/svg';
  const refractionSupported = CSS.supports('backdrop-filter', 'url("#glass-lens") blur(4px)');
  const header = document.querySelector('.app-header');
  const lenses = new Map();
  const compact = navigator.hardwareConcurrency <= 4 || navigator.deviceMemory <= 4 || !!navigator.connection?.saveData;
  let lensSequence = 0, refreshTimer = 0, highlighted = null;
  let highlightFrame = 0, highlightTarget = null, highlightX = 0, highlightY = 0;
  const lensMaps = new Map();

  // The backdrop follows the transfer direction shown in the folders panel.
  function startParticles(canvas) {
    const ctx = canvas?.getContext('2d', { alpha: true });
    if (!ctx) return;
    const root = document.documentElement;
    const pointer = { x: -500, y: -500 };
    let width = 0, height = 0, stars = [], time = 0;
    let last = 0, timer = 0, raf = 0, visible = false, away = false;
    let mode = 'static', dark = false, stopAt = 0;
    let light = compact, slow = 0;
    const tau = Math.PI * 2;
    const clamp = value => Math.max(0, Math.min(1, value));

    // Pre-render one soft point. No shadow filter, streak or separate halo pass.
    const dot = document.createElement('canvas');
    dot.width = dot.height = 24;
    const paint = dot.getContext('2d');
    if (!paint) return;
    function tint() {
      const color = dark ? '#c3ddff' : '#457ac1';
      const gradient = paint.createRadialGradient(12, 12, 0, 12, 12, 12);
      gradient.addColorStop(0, color);
      gradient.addColorStop(.35, color + 'ed');
      gradient.addColorStop(.57, color + '40');
      gradient.addColorStop(1, color + '00');
      paint.clearRect(0, 0, 24, 24);
      paint.fillStyle = gradient;
      paint.fillRect(0, 0, 24, 24);
    }

    function sizeField() {
      width = canvas.clientWidth;
      height = canvas.clientHeight;
      if (!width || !height) return;
      const scale = Math.min(devicePixelRatio || 1, light ? 1 : 1.25,
        Math.sqrt((light ? 400000 : 850000) / (width * height)));
      canvas.width = Math.floor(width * scale);
      canvas.height = Math.floor(height * scale);
      ctx.setTransform(canvas.width / width, 0, 0, canvas.height / height, 0, 0);
      const count = Math.min(light ? 70 : 168, Math.max(40, Math.round(width / 9)));
      let seed = 7391;
      function random() {
        seed ^= seed << 13; seed ^= seed >>> 17; seed ^= seed << 5;
        return (seed >>> 0) / 4294967296;
      }
      stars = Array.from({ length: count }, () => {
        const depth = random() ** 2;
        return { x: random(), y: random(), phase: random() * tau, depth, size: 2.3 + 2.5 * depth };
      });
    }

    function draw(dt, direction) {
      time += dt;
      ctx.clearRect(0, 0, width, height);
      for (const star of stars) {
        const phase = time * .17 + star.phase;
        // Integrate from the current position. Reversing a transfer never mirrors or resets the field.
        const velocity = direction ? direction * Math.min(108, width / 16) * (.55 + star.depth * .45)
          : Math.cos(phase) * (1 + star.depth * 1.6);
        star.x += velocity * dt / width;
        star.x -= Math.floor(star.x);
        const x = star.x * width;
        let y = star.y * height + Math.sin(phase + star.x * tau) * (5 + star.depth * 8);
        const dx = pointer.x - x, dy = pointer.y - y;
        const pull = clamp(1 - (dx * dx + dy * dy) / 19600);
        y += dy * pull * .1 * star.depth;
        const edge = clamp(Math.min(x, width - x) / 26);
        const quiet = .48 + .52 * clamp((Math.abs(x - width / 2) - 95) / 160);
        const twinkle = .84 + .16 * Math.sin(phase * 2);
        ctx.globalAlpha = clamp(edge * quiet * twinkle * (.4 + .4 * star.depth + .12 * pull) * (dark ? 1 : .66));
        ctx.drawImage(dot, x - star.size / 2, y - star.size / 2, star.size, star.size);
      }
      ctx.globalAlpha = 1;
    }

    function canDraw() {
      return visible && !away && !document.hidden && mode !== 'static' &&
        root.dataset.panelState !== 'closed' && width > 0 && height > 0;
    }

    function frame(now) {
      raf = 0;
      if (!canDraw()) return;
      const dt = last ? Math.min(.2, Math.max(0, now - last) / 1000) : 0;
      last = now;
      const direction = mode === 'upload' ? 1 : mode === 'download' ? -1 : 0;
      const speed = mode === 'paused' ? clamp((stopAt - now) / 700) : 1;
      const start = performance.now();
      draw(dt * speed, direction);
      if (reducedMotion.matches || !speed) return;
      const cost = performance.now() - start;
      slow = cost > 8 ? slow + 1 : Math.max(0, slow - 1);
      if (!light && slow >= 6) {
        light = true;
        sizeField();
      }
      const fps = direction ? (light ? 16 : 24) : (light ? 7 : 10);
      timer = setTimeout(() => { raf = requestAnimationFrame(frame); }, Math.max(0, 1000 / fps - cost));
    }

    function refresh() {
      clearTimeout(timer);
      cancelAnimationFrame(raf);
      last = 0;
      if (canDraw()) frame(performance.now());
    }
    function appearance() {
      const next = root.dataset.ambient || 'static';
      const isDark = root.dataset.theme === 'dark';
      if (mode === next && dark === isDark) return;
      if (next === 'paused' && mode !== 'paused') stopAt = mode === 'static' ? 0 : performance.now() + 700;
      if (mode === 'static' || dark !== isDark) { dark = isDark; tint(); }
      mode = next;
      refresh();
    }
    new MutationObserver(appearance).observe(root, { attributes: true, attributeFilter: ['data-ambient', 'data-theme'] });
    new ResizeObserver(() => { sizeField(); refresh(); }).observe(canvas);
    new IntersectionObserver(([entry]) => { visible = entry.isIntersecting; refresh(); }).observe(canvas);
    document.addEventListener('visibilitychange', refresh);
    document.addEventListener('twinsync:panel-close', refresh);
    reducedMotion.addEventListener('change', refresh);
    addEventListener('pagehide', () => { away = true; refresh(); });
    addEventListener('pageshow', () => { away = false; refresh(); });
    document.addEventListener('pointermove', e => {
      if (!canDraw() || light || reducedMotion.matches || !finePointer.matches) return;
      pointer.x = e.pageX; pointer.y = e.pageY;
    }, { passive: true });
    root.addEventListener('pointerleave', () => { pointer.x = pointer.y = -500; });
    appearance();
  }
  startParticles(document.querySelector('#ambient-particles'));

  function svg(name, attributes = {}) {
    const element = document.createElementNS(svgNS, name);
    for (const [key, value] of Object.entries(attributes)) element.setAttribute(key, value);
    return element;
  }

  // A neutral centre with a curved displacement field only around the rim.
  // The filter refracts the backdrop; labels are painted above it and stay sharp.
  function updateLens(element) {
    const record = lenses.get(element);
    if (!record || !element.isConnected) return;
    const rect = element.getBoundingClientRect();
    const w = Math.round(rect.width), h = Math.round(rect.height);
    if (!w || !h) return;
    const radius = Math.min(parseFloat(getComputedStyle(element).borderTopLeftRadius) || 12, w / 2, h / 2);
    const key = `${w}:${h}:${radius}`;
    if (record.key === key) return;
    record.key = key;
    const cached = lensMaps.get(key);
    if (cached) {
      record.image.setAttribute('href', cached);
      element.style.setProperty('--glass-refraction', `url("#${record.filter.id}")`);
      element.classList.add('has-glass-refraction');
      return;
    }
    const scale = Math.min(1, 300 / w, 160 / h);
    const map = document.createElement('canvas');
    map.width = Math.max(1, Math.round(w * scale)); map.height = Math.max(1, Math.round(h * scale));
    const mapContext = map.getContext('2d');
    if (!mapContext) return;
    const pixels = mapContext.createImageData(map.width, map.height);
    const rim = Math.min(10, radius);
    for (let y = 0; y < map.height; y++) {
      for (let x = 0; x < map.width; x++) {
        const px = (x + .5) / scale, py = (y + .5) / scale;
        const cx = Math.max(radius, Math.min(w - radius, px));
        const cy = Math.max(radius, Math.min(h - radius, py));
        const vx = px - cx, vy = py - cy;
        let nx = 0, ny = 0, distance;
        if (vx && vy) {
          const length = Math.hypot(vx, vy);
          nx = vx / length; ny = vy / length; distance = radius - length;
        } else {
          distance = px; nx = -1;
          if (w - px < distance) { distance = w - px; nx = 1; }
          if (py < distance) { distance = py; nx = 0; ny = -1; }
          if (h - py < distance) { distance = h - py; nx = 0; ny = 1; }
        }
        const bend = distance >= 0 && distance < rim ? (1 - distance / rim) ** 2 * 90 : 0;
        const index = (y * map.width + x) * 4;
        pixels.data[index] = 128 + nx * bend;
        pixels.data[index + 1] = 128 + ny * bend;
        pixels.data[index + 2] = 128; pixels.data[index + 3] = 255;
      }
    }
    mapContext.putImageData(pixels, 0, 0);
    const mapURL = map.toDataURL();
    lensMaps.set(key, mapURL);
    if (lensMaps.size > 32) lensMaps.delete(lensMaps.keys().next().value);
    record.image.setAttribute('href', mapURL);
    element.style.setProperty('--glass-refraction', `url("#${record.filter.id}")`);
    element.classList.add('has-glass-refraction');
  }

  const sizeObserver = new ResizeObserver(entries => {
    for (const { target } of entries) updateLens(target);
  });

  function refreshGlass() {
    for (const [element, record] of lenses) {
      if (!element.isConnected || compact || reducedMotion.matches) {
        element.classList.remove('has-glass-refraction');
        element.style.removeProperty('--glass-refraction');
        sizeObserver.unobserve(element); record.filter.remove(); lenses.delete(element);
      }
    }
    if (!refractionSupported || compact || reducedMotion.matches) return;
    const targets = document.querySelectorAll('.hero-actions .btn-primary, .modal-foot .btn-primary, .row-menu[open] .row-menu-popover');
    for (const element of targets) {
      if (!lenses.has(element)) {
        const filter = svg('filter', { id: `glass-lens-${++lensSequence}`, x: '0%', y: '0%', width: '100%', height: '100%', 'color-interpolation-filters': 'sRGB' });
        const image = svg('feImage', { x: '0', y: '0', width: '100%', height: '100%', preserveAspectRatio: 'none', result: 'rim' });
        filter.append(image, svg('feDisplacementMap', { in: 'SourceGraphic', in2: 'rim', scale: '12', xChannelSelector: 'R', yChannelSelector: 'G' }));
        definitions.appendChild(filter);
        lenses.set(element, { filter, image, key: '' }); sizeObserver.observe(element);
      }
      updateLens(element);
    }
  }

  function queueGlass() { clearTimeout(refreshTimer); refreshTimer = setTimeout(refreshGlass, 40); }
  const contentObserver = new MutationObserver(changes => {
    // Progress and relative-time text updates cannot add or remove glass surfaces.
    if (changes.some(change => change.type === 'attributes' ||
        Array.from(change.addedNodes).some(node => node.nodeType === 1) ||
        Array.from(change.removedNodes).some(node => node.nodeType === 1))) {
      queueGlass();
    }
  });
  for (const scope of [document.querySelector('#view'), document.querySelector('#modal-root')]) {
    if (scope) contentObserver.observe(scope, { childList: true, subtree: true, attributes: true, attributeFilter: ['open'] });
  }
  function updateHighlight() {
    highlightFrame = 0;
    const target = highlightTarget;
    if (highlighted && highlighted !== target) highlighted.classList.remove('is-glass-hovered');
    highlighted = target;
    if (target?.isConnected) {
      const box = target.getBoundingClientRect();
      target.style.setProperty('--glass-x', `${((highlightX - box.left) / box.width * 100).toFixed(1)}%`);
      target.style.setProperty('--glass-y', `${((highlightY - box.top) / box.height * 100).toFixed(1)}%`);
      target.classList.add('is-glass-hovered');
    }
  }
  document.addEventListener('pointermove', event => {
    if (compact || document.hidden || !finePointer.matches || reducedMotion.matches) return;
    highlightX = event.clientX; highlightY = event.clientY;
    highlightTarget = event.target.closest?.('.btn, .row-menu-popover, .panel, .table-shell, .identity-card, .pairing-card, .peer-card, .settings-card, .info-card');
    if (!highlightFrame && (highlightTarget || highlighted)) highlightFrame = requestAnimationFrame(updateHighlight);
  }, { passive: true });
  document.documentElement.addEventListener('pointerleave', () => {
    cancelAnimationFrame(highlightFrame); highlightFrame = 0; highlightTarget = null;
    highlighted?.classList.remove('is-glass-hovered'); highlighted = null;
  });
  const scroll = () => header?.classList.toggle('is-scrolled', scrollY > 24);
  addEventListener('scroll', scroll, { passive: true });
  document.addEventListener('twinsync:panel-close', () => {
    cancelAnimationFrame(highlightFrame);
    clearTimeout(refreshTimer);
    contentObserver.disconnect();
    sizeObserver.disconnect();
  });
  reducedMotion.addEventListener('change', () => {
    highlighted?.classList.remove('is-glass-hovered');
    highlighted = null;
    queueGlass();
  });
  scroll();
  refreshGlass();
})();

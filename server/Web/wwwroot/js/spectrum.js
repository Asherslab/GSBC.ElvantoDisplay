// The RF Explorer's live spectrum, for the Spectrum page (GET /api/spectrum/stream, server-sent events). Sweeps arrive about 8 a
// second and are drawn here, on one canvas, without going through Blazor: the live trace in bone, the peak hold in muted bone,
// the mics' channels as marked lines, and a waterfall beneath in a lead-to-bone ramp (Desk keeps saturated colour for stations
// and status). The page hears only the status, the channels and whether the stream is open; each mic's level is written
// straight into its row (data-level / data-peak), four times a second.

const DB_TOP = -20, DB_BOTTOM = -120;         // the trace's scale, dBm
const COLOURS = { ground: '#101114', rule: '#2a2c33', lead: '#0a0b0d', bone: '#ece8df', muted: '#a9a59b' };
const FONT = '"Hanken Grotesk", system-ui, sans-serif';
const MINUS = '−';

export function start(url, canvas, readout, page) {
  const ctx = canvas.getContext('2d');
  const waterfall = document.createElement('canvas');   // its own pixels, shifted down a row per sweep
  const wctx = waterfall.getContext('2d');
  const ramp = makeRamp();
  let range = null;        // { startHz, stepHz, points }
  let sweep = null;        // Float32Array of dBm
  let peak = null;
  let channels = [];
  let peakHold = true;
  let cursor = null;       // index of the reading under the pointer, or null
  let floor = -110;        // the waterfall's noise floor, followed slowly
  let frame = 0, lastLevels = 0, lastLabel = 0;
  let size = { w: 0, h: 0, dpr: 1 };

  const source = new EventSource(url);
  source.onopen = () => page.invokeMethodAsync('Opened');
  source.onerror = () => page.invokeMethodAsync('Lost');
  source.addEventListener('status', e => {
    const status = JSON.parse(e.data);
    const r = status.range;
    const next = r ? { startHz: r.startHz, stepHz: r.stepHz, points: r.points } : null;
    if (!same(range, next)) {
      range = next;
      sweep = peak = null;
      wctx.clearRect(0, 0, waterfall.width, waterfall.height);
    }
    if (!status.connected) sweep = null;
    page.invokeMethodAsync('Status', e.data);
    draw();
  });
  source.addEventListener('channels', e => {
    channels = JSON.parse(e.data);
    page.invokeMethodAsync('Channels', e.data);
    draw();
  });
  source.onmessage = e => {
    if (!range) return;
    const bytes = Uint8Array.from(atob(e.data), c => c.charCodeAt(0));
    if (bytes.length !== range.points) return;
    sweep = Float32Array.from(bytes, b => -b / 2);
    if (!peak || !peakHold) peak = Float32Array.from(sweep);
    else for (let i = 0; i < sweep.length; i++) peak[i] = Math.max(peak[i], sweep[i]);
    followFloor(sweep);
    addWaterfallRow();
    draw();
  };

  // --- Sizing --------------------------------------------------------------------------------------------------------------

  const observer = new ResizeObserver(() => resize());
  observer.observe(canvas);
  document.fonts?.ready.then(draw);

  function resize() {
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    const w = Math.round(canvas.clientWidth * dpr), h = Math.round(canvas.clientHeight * dpr);
    if (w === canvas.width && h === canvas.height) return;
    canvas.width = w; canvas.height = h;
    size = { w: canvas.clientWidth, h: canvas.clientHeight, dpr };
    const g = geometry();
    // Keep the waterfall's history, stretched to the new width.
    const old = document.createElement('canvas');
    old.width = waterfall.width; old.height = waterfall.height;
    if (old.width && old.height) old.getContext('2d').drawImage(waterfall, 0, 0);
    waterfall.width = Math.max(1, Math.round(g.plotW * dpr));
    waterfall.height = Math.max(1, Math.round(g.wfH * dpr));
    if (old.width && old.height) wctx.drawImage(old, 0, 0, old.width, old.height, 0, 0, waterfall.width, waterfall.height);
    draw();
  }

  // Where everything sits, in CSS pixels: the trace on top, the frequency labels, then the waterfall.
  function geometry() {
    const narrow = size.w < 560;
    const left = narrow ? 34 : 44, right = narrow ? 8 : 12;
    const top = 26;   // room for the channels' names
    const axis = 22;
    const wfH = Math.round(Math.max(90, size.h * (narrow ? 0.36 : 0.38)));
    const traceH = Math.max(80, size.h - top - axis - wfH);
    return { narrow, left, right, top, axis, plotW: Math.max(1, size.w - left - right), traceH, axisY: top + traceH, wfY: top + traceH + axis, wfH };
  }

  // --- Drawing -------------------------------------------------------------------------------------------------------------

  function draw() {
    if (frame) return;
    frame = requestAnimationFrame(paint);
  }

  function paint() {
    frame = 0;
    const { dpr } = size;
    const g = geometry();
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    ctx.fillStyle = COLOURS.ground;
    ctx.fillRect(0, 0, size.w, size.h);
    ctx.font = `500 11px ${FONT}`;
    ctx.textBaseline = 'middle';

    // dB grid: a rule every 10 dB, labelled every 20 (every 30 on a short trace).
    const every = g.traceH < 180 ? 30 : 20;
    for (let db = DB_BOTTOM; db <= DB_TOP; db += 10) {
      const y = Math.round(yOf(db, g)) + 0.5;
      ctx.fillStyle = COLOURS.rule;
      ctx.fillRect(g.left, y - 0.5, g.plotW, 1);
      if ((db - DB_BOTTOM) % every === 0 && db < DB_TOP) {
        ctx.fillStyle = COLOURS.muted;
        ctx.textAlign = 'right';
        ctx.fillText(dbText(db), g.left - 6, y);
      }
    }

    if (range) {
      // Frequency grid: steps of 1, 2 or 5 × 10ⁿ, about one per 80 px.
      const start = range.startHz, stop = range.startHz + range.stepHz * (range.points - 1);
      const step = niceStep((stop - start) / Math.max(3, Math.floor(g.plotW / 80)));
      ctx.textAlign = 'center';
      for (let f = Math.ceil(start / step) * step; f <= stop; f += step) {
        const x = Math.round(xOfHz(f, g)) + 0.5;
        ctx.fillStyle = COLOURS.rule;
        ctx.fillRect(x - 0.5, g.top, 1, g.traceH);
        ctx.fillStyle = COLOURS.muted;
        ctx.fillText(mhz(f, step), clamp(x, g.left + 16, g.left + g.plotW - 16), g.axisY + g.axis / 2);
      }

      drawChannels(g);

      if (peak && peakHold) line(peak, g, 'rgba(169,165,155,0.75)', 1);
      if (sweep) {
        // A faint wash under the live trace, then the trace itself.
        ctx.beginPath();
        ctx.moveTo(xOf(0, g), g.axisY);
        for (let i = 0; i < sweep.length; i++) ctx.lineTo(xOf(i, g), yOf(sweep[i], g));
        ctx.lineTo(xOf(sweep.length - 1, g), g.axisY);
        ctx.closePath();
        ctx.fillStyle = 'rgba(236,232,223,0.07)';
        ctx.fill();
        line(sweep, g, COLOURS.bone, 1.5);
      }
      drawCursor(g);
    }

    // The waterfall, under a 1px rule.
    ctx.fillStyle = COLOURS.lead;
    ctx.fillRect(g.left, g.wfY, g.plotW, g.wfH);
    if (waterfall.width > 1) ctx.drawImage(waterfall, g.left, g.wfY, g.plotW, g.wfH);
    ctx.fillStyle = COLOURS.rule;
    ctx.fillRect(g.left, g.wfY, g.plotW, 1);
    if (cursor !== null && range) {
      ctx.fillStyle = 'rgba(236,232,223,0.5)';
      ctx.fillRect(Math.round(xOf(cursor, g)), g.wfY, 1, g.wfH);
    }

    const now = performance.now();
    if (now - lastLevels > 250) { lastLevels = now; writeLevels(); }
    if (now - lastLabel > 2000) { lastLabel = now; describe(); }
  }

  function line(values, g, colour, width) {
    ctx.beginPath();
    for (let i = 0; i < values.length; i++) {
      const x = xOf(i, g), y = yOf(values[i], g);
      i ? ctx.lineTo(x, y) : ctx.moveTo(x, y);
    }
    ctx.strokeStyle = colour;
    ctx.lineWidth = width;
    ctx.lineJoin = 'round';
    ctx.stroke();
  }

  // Each mic's channel: a dotted line at its frequency and its name above the trace, in two staggered rows when they crowd.
  function drawChannels(g) {
    const start = range.startHz, stop = range.startHz + range.stepHz * (range.points - 1);
    const ends = [-Infinity, -Infinity];
    ctx.font = `700 11px ${FONT}`;
    ctx.textAlign = 'left';
    for (const c of channels) {
      const hz = c.frequencyKHz * 1000;
      if (hz < start || hz > stop) continue;
      const x = Math.round(xOfHz(hz, g)) + 0.5;
      ctx.strokeStyle = 'rgba(236,232,223,0.45)';
      ctx.lineWidth = 1;
      ctx.setLineDash([2, 3]);
      ctx.beginPath(); ctx.moveTo(x, g.top - 4); ctx.lineTo(x, g.axisY); ctx.stroke();
      ctx.setLineDash([]);
      const name = c.name.length > 18 ? c.name.slice(0, 17) + '…' : c.name;
      const w = ctx.measureText(name).width;
      const lx = clamp(x - w / 2, 2, size.w - w - 2);
      const row = lx > ends[0] + 6 ? 0 : lx > ends[1] + 6 ? 1 : 0;
      ends[row] = lx + w;
      const ly = row ? 19 : 8;
      ctx.fillStyle = COLOURS.ground;
      ctx.fillRect(lx - 3, ly - 7, w + 6, 14);
      ctx.fillStyle = COLOURS.bone;
      ctx.fillText(name, lx, ly);
    }
    ctx.font = `500 11px ${FONT}`;
  }

  function drawCursor(g) {
    if (cursor === null || !sweep) {
      readout.textContent = '';
      return;
    }
    const x = Math.round(xOf(cursor, g)) + 0.5, y = yOf(sweep[cursor], g);
    ctx.fillStyle = 'rgba(236,232,223,0.6)';
    ctx.fillRect(x - 0.5, g.top, 1, g.traceH);
    ctx.fillStyle = COLOURS.bone;
    ctx.fillRect(x - 3.5, y - 3.5, 7, 7);
    const hz = range.startHz + range.stepHz * cursor;
    readout.textContent = `${(hz / 1e6).toFixed(3)} MHz · ${dbText(sweep[cursor], 1)} dBm` + (peak && peakHold ? ` · peak ${dbText(peak[cursor], 1)}` : '');
  }

  // --- Waterfall -----------------------------------------------------------------------------------------------------------

  function addWaterfallRow() {
    const w = waterfall.width, h = waterfall.height;
    if (w < 2 || h < 2) return;
    const rowH = Math.max(1, Math.round(size.dpr));
    wctx.drawImage(waterfall, 0, 0, w, h - rowH, 0, rowH, w, h - rowH);
    const row = wctx.createImageData(w, 1);
    const n = sweep.length, span = 50;
    for (let x = 0; x < w; x++) {
      // The strongest reading this column covers, so a narrow carrier never falls between pixels.
      const a = Math.floor((x / w) * (n - 1)), b = Math.max(a, Math.floor(((x + 1) / w) * (n - 1)));
      let v = -200;
      for (let i = a; i <= b; i++) v = Math.max(v, sweep[i]);
      const t = clamp((v - floor) / span, 0, 1);
      const [r, gg, bb] = ramp[Math.round(t * 255)];
      const o = x * 4;
      row.data[o] = r; row.data[o + 1] = gg; row.data[o + 2] = bb; row.data[o + 3] = 255;
    }
    for (let y = 0; y < rowH; y++) wctx.putImageData(row, 0, y);
  }

  // The noise floor: the quietest fifth of the sweep, followed slowly, so the waterfall's dark is always "nothing there".
  function followFloor(values) {
    const sorted = Float32Array.from(values).sort();
    const q = sorted[Math.floor(sorted.length * 0.2)];
    floor = floor * 0.95 + (q + 2) * 0.05;
  }

  // --- Levels and description ----------------------------------------------------------------------------------------------

  function levelAt(values, khz) {
    if (!values || !range) return null;
    const hz = khz * 1000, i = (hz - range.startHz) / range.stepHz;
    if (i < -0.5 || i > range.points - 0.5) return null;
    // Within ±100 kHz of the channel (a mic's carrier is about 200 kHz wide), or the nearest reading on a wide sweep.
    const reach = Math.max(0.5, 100_000 / range.stepHz);
    let v = -200;
    for (let k = Math.max(0, Math.ceil(i - reach)); k <= Math.min(values.length - 1, Math.floor(i + reach)); k++) v = Math.max(v, values[k]);
    return v > -200 ? v : values[clamp(Math.round(i), 0, values.length - 1)];
  }

  function writeLevels() {
    for (const c of channels) {
      const level = document.querySelector(`[data-level="${c.id}"]`);
      const held = document.querySelector(`[data-peak="${c.id}"]`);
      const v = levelAt(sweep, c.frequencyKHz), p = levelAt(peakHold ? peak : null, c.frequencyKHz);
      if (level) level.textContent = v === null ? (range && sweep ? 'Not in range' : '') : `${dbText(v, 0)} dBm`;
      if (held) held.textContent = p === null || v === null ? '' : `peak ${dbText(p, 0)}`;
    }
  }

  function describe() {
    if (!sweep || !range) {
      canvas.setAttribute('aria-label', 'Spectrum: no sweep yet');
      return;
    }
    let best = 0;
    for (let i = 1; i < sweep.length; i++) if (sweep[i] > sweep[best]) best = i;
    const start = range.startHz / 1e6, stop = (range.startHz + range.stepHz * (range.points - 1)) / 1e6;
    canvas.setAttribute('aria-label',
      `Spectrum from ${start.toFixed(1)} to ${stop.toFixed(1)} MHz. Strongest signal ${dbText(sweep[best], 0)} dBm at ${((range.startHz + range.stepHz * best) / 1e6).toFixed(3)} MHz.`);
  }

  // --- Pointer: read a frequency by pointing, tapping or dragging (vertical drags still scroll the page) ----------------------

  function pick(e) {
    if (!range) return;
    const g = geometry(), box = canvas.getBoundingClientRect();
    const x = e.clientX - box.left - g.left;
    cursor = clamp(Math.round((x / g.plotW) * (range.points - 1)), 0, range.points - 1);
    draw();
  }
  canvas.addEventListener('pointerdown', pick);
  canvas.addEventListener('pointermove', e => { if (e.pointerType === 'mouse' || e.buttons) pick(e); });
  canvas.addEventListener('pointerleave', e => { if (e.pointerType === 'mouse') { cursor = null; draw(); } });
  canvas.addEventListener('keydown', e => {
    if (!range) return;
    const step = e.shiftKey ? 10 : 1;
    if (e.key === 'ArrowRight') cursor = Math.min(range.points - 1, (cursor ?? -1) + step);
    else if (e.key === 'ArrowLeft') cursor = Math.max(0, (cursor ?? range.points) - step);
    else if (e.key === 'Escape') cursor = null;
    else return;
    e.preventDefault();
    draw();
  });

  // --- Helpers -------------------------------------------------------------------------------------------------------------

  function xOf(i, g) { return g.left + (range.points > 1 ? (i / (range.points - 1)) * g.plotW : 0); }
  function xOfHz(hz, g) { return xOf((hz - range.startHz) / range.stepHz, g); }
  function yOf(db, g) { return g.top + ((DB_TOP - clamp(db, DB_BOTTOM, DB_TOP)) / (DB_TOP - DB_BOTTOM)) * g.traceH; }

  return {
    close() { source.close(); observer.disconnect(); if (frame) cancelAnimationFrame(frame); },
    setPeakHold(on) { peakHold = on; peak = sweep ? Float32Array.from(sweep) : null; draw(); },
    clearPeaks() { peak = sweep ? Float32Array.from(sweep) : null; draw(); },
  };
}

function same(a, b) { return a === b || (a && b && a.startHz === b.startHz && a.stepHz === b.stepHz && a.points === b.points); }
function clamp(v, lo, hi) { return Math.min(hi, Math.max(lo, v)); }
function dbText(db, digits = 0) { const s = Math.abs(db).toFixed(digits); return db < 0 && Number(s) !== 0 ? MINUS + s : s; }
// The step of 1, 2 or 5 × 10ⁿ nearest the raw one (on a log scale).
function niceStep(raw) {
  const p = Math.pow(10, Math.floor(Math.log10(raw)));
  return [1, 2, 5, 10].map(m => m * p).reduce((a, b) => Math.abs(Math.log(b / raw)) < Math.abs(Math.log(a / raw)) ? b : a);
}
function mhz(hz, step) { const digits = step >= 1e6 ? 0 : step >= 1e5 ? 1 : step >= 1e4 ? 2 : 3; return (hz / 1e6).toFixed(digits); }

// The waterfall's ramp: lead for nothing, through raised and muted, to bone for the strongest.
function makeRamp() {
  const stops = [[0, [10, 11, 13]], [0.3, [33, 36, 43]], [0.7, [169, 165, 155]], [1, [236, 232, 223]]];
  const out = [];
  for (let i = 0; i < 256; i++) {
    const t = i / 255;
    let k = 0;
    while (k < stops.length - 2 && t > stops[k + 1][0]) k++;
    const [t0, c0] = stops[k], [t1, c1] = stops[k + 1];
    const u = (t - t0) / (t1 - t0);
    out.push(c0.map((c, j) => Math.round(c + (c1[j] - c) * u)));
  }
  return out;
}

// A roster as a picture, for the team's chat: drawn on a canvas from names only (the page sends nothing else: no
// warnings, flags, advanced marks or who auto-filled), then copied, else shared (phones), else downloaded.
//
// spec: { title, sub, columns: [{ name, glass, on }], rows: [{ day, time, name, cells: [[name, ...], ...] }] }

const ground = "#101114", raised = "#191b21", raised2 = "#21242b", bone = "#ece8df", muted = "#a9a59b", rule = "#2a2c33", lead = "#0a0b0d";
const font = '"Hanken Grotesk", system-ui, sans-serif';
const scale = 2, pad = 28, cellPad = 12, line = 20, headH = 44;

export function draw(spec) {
  const probe = document.createElement("canvas").getContext("2d");
  const w = (text, weight, size) => { probe.font = `${weight} ${size}px ${font}`; return probe.measureText(text).width; };

  // Column widths from what's in them.
  const firstW = Math.max(150, ...spec.rows.map(r => Math.max(w(r.day, 800, 15), w(`${r.time}  ${r.name}`, 400, 13)))) + cellPad * 2;
  const colW = spec.columns.map((c, i) =>
    Math.max(96, w(c.name, 800, 12) + 22, ...spec.rows.flatMap(r => (r.cells[i] || []).map(n => w(n, 600, 15)))) + cellPad * 2);
  const rowH = spec.rows.map(r => Math.max(2, ...r.cells.map(c => (c || []).length)) * line + cellPad * 2 - 4);
  const tableW = firstW + colW.reduce((a, b) => a + b, 0);
  const width = Math.max(tableW, w(spec.title, 800, 26) + 40) + pad * 2;
  const top = pad + 34 + (spec.sub ? 24 : 0) + 18;
  const height = top + headH + rowH.reduce((a, b) => a + b, 0) + pad;

  const canvas = document.createElement("canvas");
  canvas.width = Math.ceil(width * scale);
  canvas.height = Math.ceil(height * scale);
  const g = canvas.getContext("2d");
  g.scale(scale, scale);
  g.textBaseline = "top";
  g.fillStyle = ground;
  g.fillRect(0, 0, width, height);

  g.fillStyle = bone;
  g.font = `800 26px ${font}`;
  g.fillText(spec.title, pad, pad);
  if (spec.sub) {
    g.fillStyle = muted;
    g.font = `400 14px ${font}`;
    g.fillText(spec.sub, pad, pad + 36);
  }

  // The header: each position in its station's glass, lead lines between, as on the page.
  let x = pad + firstW;
  g.fillStyle = lead;
  g.fillRect(pad, top, tableW, headH);
  spec.columns.forEach((c, i) => {
    g.fillStyle = c.glass || raised2;
    g.fillRect(x + 1, top + 1, colW[i] - 2, headH - 2);
    g.fillStyle = c.glass ? c.on : bone;
    g.font = `800 12px ${font}`;
    g.fillText(c.name.toUpperCase(), x + cellPad, top + 16);
    x += colW[i];
  });

  let y = top + headH;
  spec.rows.forEach((r, ri) => {
    g.fillStyle = ri % 2 ? raised : ground;
    g.fillRect(pad, y, tableW, rowH[ri]);
    g.fillStyle = rule;
    g.fillRect(pad, y + rowH[ri] - 1, tableW, 1);
    g.fillStyle = bone;
    g.font = `800 15px ${font}`;
    g.fillText(r.day, pad + cellPad, y + cellPad);
    g.fillStyle = muted;
    g.font = `400 13px ${font}`;
    g.fillText(`${r.time}  ${r.name}`, pad + cellPad, y + cellPad + line);
    let cx = pad + firstW;
    r.cells.forEach((names, i) => {
      g.fillStyle = rule;
      g.fillRect(cx, y, 1, rowH[ri]);
      g.fillStyle = bone;
      g.font = `600 15px ${font}`;
      (names || []).forEach((n, k) => g.fillText(n, cx + cellPad, y + cellPad + k * line));
      if (!names || names.length === 0) {
        g.fillStyle = muted;
        g.fillText("–", cx + cellPad, y + cellPad);
      }
      cx += colW[i];
    });
    y += rowH[ri];
  });
  return canvas;
}

const png = canvas => new Promise((ok, fail) => canvas.toBlob(b => (b ? ok(b) : fail(new Error("no image"))), "image/png"));

// "copied", "shared", "downloaded" or "cancelled". Call it straight from the click: Safari copies only within it.
export async function share(spec, file) {
  // Nothing awaited before the copy: Safari would no longer count it as the click's.
  const blob = Promise.resolve(document.fonts?.ready).then(() => png(draw(spec)));
  try {
    await navigator.clipboard.write([new ClipboardItem({ "image/png": blob })]);
    return "copied";
  } catch { /* fall through: Firefox, or not allowed */ }
  const f = new File([await blob], file, { type: "image/png" });
  if (navigator.canShare?.({ files: [f] })) {
    try {
      await navigator.share({ files: [f] });
      return "shared";
    } catch (e) {
      if (e?.name === "AbortError") return "cancelled";
    }
  }
  const a = document.createElement("a");
  a.href = URL.createObjectURL(f);
  a.download = file;
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 10000);
  return "downloaded";
}

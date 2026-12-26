/** Turns the character shapes the game sends (coverage per pixel) into a web font named "Terraria". */
window.gameFont = function (m) {
  "use strict";
  const U = 40, EM = 24, BASE = 18, CUT = 80, bytes = (n) => new Uint8Array(n);

  /** Outlines where coverage crosses CUT (below half, or thin joins like those in 8 break), placed between pixels so slanted lines stay smooth. */
  function outlines(w, h, alpha) {
    const W = w + 2, at = (x, y) => (x < 1 || y < 1 || x > w || y > h ? 0 : alpha[(y - 1) * w + x - 1]);
    const next = new Map(), place = new Map();
    // Edges are numbered by the grid point they start from; the odd ones go down, the even ones right.
    const across = (x, y) => edge((y * W + x) * 2, x, y, at(x, y), at(x + 1, y), 1, 0);
    const down = (x, y) => edge((y * W + x) * 2 + 1, x, y, at(x, y), at(x, y + 1), 0, 1);
    function edge(key, x, y, a, b, dx, dy) {
      const t = (CUT - a) / (b - a);
      place.set(key, [x + dx * t - 0.5, y + dy * t - 0.5]);
      return key;
    }
    const cases = { 8: "TL", 4: "RT", 2: "BR", 1: "LB", 12: "RL", 6: "BT", 3: "LR", 9: "TB", 14: "BL", 7: "LT", 11: "TR", 13: "RB", 10: "TLBR", 5: "RTLB" };
    for (let y = 0; y <= h; y++) for (let x = 0; x <= w; x++) {
      const path = cases[(at(x, y) > CUT ? 8 : 0) + (at(x + 1, y) > CUT ? 4 : 0) + (at(x + 1, y + 1) > CUT ? 2 : 0) + (at(x, y + 1) > CUT ? 1 : 0)] || "";
      const side = { T: () => across(x, y), B: () => across(x, y + 1), L: () => down(x, y), R: () => down(x + 1, y) };
      for (let i = 0; i < path.length; i += 2) next.set(side[path[i]](), side[path[i + 1]]());
    }
    const shapes = [];
    while (next.size) {
      const start = next.keys().next().value, shape = [];
      for (let key = start; next.has(key);) { shape.push(place.get(key)); const to = next.get(key); next.delete(key); key = to; }
      if (shape.length > 2) shapes.push(shape);
    }
    return shapes;
  }

  class Writer {
    constructor() { this.data = []; }
    u8(...v) { for (const x of v) this.data.push(x & 255); return this; }
    u16(...v) { for (const x of v) this.data.push((x >> 8) & 255, x & 255); return this; }
    u32(...v) { for (const x of v) this.data.push((x >>> 24) & 255, (x >>> 16) & 255, (x >>> 8) & 255, x & 255); return this; }
    get length() { return this.data.length; }
  }

  const list = m.glyphs.slice().sort((a, b) => a[0] - b[0]);
  const glyf = new Writer(), loca = [0, 0], metrics = [[EM * U / 2, 0]];
  let maxPoints = 0, maxContours = 0, widest = 0;
  for (const [, w, h, px, py, a, b, c, text] of list) {
    const raw = atob(text), alpha = bytes(raw.length);
    for (let i = 0; i < raw.length; i++) alpha[i] = raw.charCodeAt(i);
    const shapes = outlines(w, h, alpha).map((s) => s.map(([x, y]) => [Math.round((a + px + x) * U), Math.round((BASE - py - y) * U)]));
    const all = shapes.flat(), xs = all.map((p) => p[0]), ys = all.map((p) => p[1]);
    if (all.length) {
      const box = [Math.min(...xs), Math.min(...ys), Math.max(...xs), Math.max(...ys)];
      glyf.u16(shapes.length, ...box);
      let end = -1;
      for (const s of shapes) glyf.u16(end += s.length);
      glyf.u16(0);
      for (const _ of all) glyf.u8(1);
      for (const axis of [0, 1]) { let last = 0; for (const p of all) { glyf.u16(p[axis] - last); last = p[axis]; } }
      while (glyf.length % 4) glyf.u8(0);
      maxPoints = Math.max(maxPoints, all.length); maxContours = Math.max(maxContours, shapes.length);
    }
    loca.push(glyf.length);
    const advance = Math.max(0, Math.round((a + b + c + m.spacing) * U));
    widest = Math.max(widest, advance);
    metrics.push([advance, all.length ? Math.min(...xs) : 0]);
  }
  const count = list.length + 1, up = 20 * U, low = 8 * U;

  const segments = [];
  list.forEach(([code], i) => {
    const last = segments[segments.length - 1];
    if (last && last.end === code - 1) last.end = code; else segments.push({ start: code, end: code, glyph: i + 1 });
  });
  segments.push({ start: 0xffff, end: 0xffff, glyph: 0x10000 });
  const n = segments.length, power = 2 ** Math.floor(Math.log2(n));
  const cmap = new Writer().u16(0, 1, 3, 1).u32(12).u16(4, 16 + 8 * n, 0, 2 * n, 2 * power, Math.log2(power), 2 * (n - power));
  for (const s of segments) cmap.u16(s.end);
  cmap.u16(0);
  for (const s of segments) cmap.u16(s.start);
  for (const s of segments) cmap.u16(s.glyph - s.start);
  for (const _ of segments) cmap.u16(0);

  const names = [[1, "Terraria"], [2, "Regular"], [3, "Terraria"], [4, "Terraria"], [6, "Terraria"]];
  const name = new Writer().u16(0, names.length, 6 + 12 * names.length), strings = new Writer();
  for (const [id, text] of names) { name.u16(3, 1, 0x409, id, text.length * 2, strings.length); for (const ch of text) strings.u16(ch.charCodeAt(0)); }
  name.data.push(...strings.data);

  const hmtx = new Writer();
  for (const [advance, left] of metrics) hmtx.u16(advance, left);
  const tables = {
    "OS/2": new Writer().u16(4, widest / 2, 400, 5, 0, 200, 200, 0, 100, 200, 200, 0, 400, 40, 300, 0).u8(0, 0, 0, 0, 0, 0, 0, 0, 0, 0).u32(3, 0, 0, 0)
      .u8(32, 32, 32, 32).u16(0x40, list[0][0], list[list.length - 1][0], up, -low, 0, up, low).u32(1, 0).u16(9 * U, 13 * U, 0, 32, 1),
    cmap, glyf,
    head: new Writer().u32(0x10000, 0x10000, 0, 0x5f0f3cf5).u16(0, EM * U).u32(0, 0, 0, 0).u16(-EM * U, -EM * U, 2 * EM * U, 2 * EM * U, 0, 8, 2, 1, 0),
    hhea: new Writer().u32(0x10000).u16(up, -low, 0, widest, 0, 0, widest, 1, 0, 0, 0, 0, 0, 0, 0, count),
    hmtx, loca: new Writer().u32(...loca),
    maxp: new Writer().u32(0x10000).u16(count, maxPoints, maxContours, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0),
    name, post: new Writer().u32(0x30000, 0).u16(-100, 50).u32(0, 0, 0, 0, 0),
  };
  const tags = Object.keys(tables).sort(), p2 = 2 ** Math.floor(Math.log2(tags.length));
  const file = new Writer().u32(0x10000).u16(tags.length, p2 * 16, Math.log2(p2), (tags.length - p2) * 16);
  let offset = 12 + 16 * tags.length;
  for (const tag of tags) {
    const data = tables[tag].data, size = data.length;
    while (data.length % 4) data.push(0);
    let sum = 0;
    for (let i = 0; i < data.length; i += 4) sum = (sum + ((data[i] << 24) | (data[i + 1] << 16) | (data[i + 2] << 8) | data[i + 3])) >>> 0;
    file.u8(...[...tag].map((ch) => ch.charCodeAt(0))).u32(sum, offset, size);
    offset += data.length;
  }
  const out = bytes(offset);
  out.set(file.data);
  let o = file.length;
  for (const tag of tags) { out.set(tables[tag].data, o); o += tables[tag].data.length; }
  const face = new FontFace("Terraria", out.buffer);
  return face.load().then((f) => { document.fonts.add(f); return f; });
};

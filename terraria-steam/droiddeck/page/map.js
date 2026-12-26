/** The explored map: drag, pinch, tap to zoom in from the whole world, hold for a block's name. */
window.createMap = function (canvas, hooks) {
  "use strict";
  const MAX_MARKS = 30;
  const frame = document.createElement("canvas"), pixels = frame.getContext("2d"), context = canvas.getContext("2d");
  let view = null, player = { x: 0, y: 0 }, npcs = [], marks = [], chosen = -1, world = "";
  let active = false, seq = 0, want = { mode: "follow", x: 0, y: 0, step: 2 };
  let shift = { x: 0, y: 0, scale: 1, cx: 0, cy: 0 }, shiftSeq = 0, hint = "", hintTimer = 0;

  const clamp = (v, low, high) => Math.max(low, Math.min(high, v));
  const unit = () => Math.min(innerWidth, innerHeight) / 100;
  function grid() {
    const aspect = canvas.width / Math.max(1, canvas.height);
    let cols = Math.round(Math.sqrt(12000 * aspect)), rows = Math.round(12000 / Math.max(1, cols));
    if (cols > 128) { cols = 128; rows = Math.round(128 / aspect); }
    if (rows > 128) { rows = 128; cols = Math.round(128 * aspect); }
    return { cols: clamp(cols, 40, 128), rows: clamp(rows, 40, 128) };
  }
  function request(mode, x, y, step) {
    want = { mode, x: Math.round(x), y: Math.round(y), step: clamp(Math.round(step), 1, 128) };
    if (view) { want.x = clamp(want.x, 0, view.worldWidth - 1); want.y = clamp(want.y, 0, view.worldHeight - 1); }
    ask();
  }
  function ask() {
    hooks.send("map_view", Object.assign({ mode: want.mode, centerX: want.x, centerY: want.y, step: want.step, seq: ++seq, active }, grid()));
  }
  const worldStep = () => { const g = grid(); return view ? Math.max(Math.ceil(view.worldWidth / g.cols), Math.ceil(view.worldHeight / g.rows)) : 128; };

  /** Where the frame is drawn, in canvas pixels, including an unfinished drag or pinch. */
  function target() {
    const scale = Math.min(canvas.width / frame.width, canvas.height / frame.height);
    const w = frame.width * scale, h = frame.height * scale;
    const x = (canvas.width - w) / 2, y = (canvas.height - h) / 2, s = shift.scale;
    return { x: shift.cx + (x - shift.cx) * s + shift.x, y: shift.cy + (y - shift.cy) * s + shift.y, w: w * s, h: h * s };
  }
  function toScreen(x, y, t) {
    return { x: t.x + ((x + 0.5 - view.originX) / view.spanX) * t.w, y: t.y + ((y + 0.5 - view.originY) / view.spanY) * t.h };
  }
  function toWorld(px, py, t) {
    return { x: view.originX + ((px - t.x) / t.w) * view.spanX, y: view.originY + ((py - t.y) / t.h) * view.spanY };
  }
  const settle = () => { shift = { x: 0, y: 0, scale: 1, cx: 0, cy: 0 }; };

  function direction(mark) {
    const dx = mark.x - player.x, dy = mark.y - player.y, parts = [];
    if (dx) parts.push(Math.abs(dx) + (dx > 0 ? " east" : " west"));
    if (dy) parts.push(Math.abs(dy) + (dy > 0 ? " down" : " up"));
    return parts.join(", ") || "here";
  }
  function info() {
    hooks.info(hint || (!view ? "Waiting for the map" : marks[chosen] ? "Mark " + (chosen + 1) + ": " + direction(marks[chosen])
      : want.mode === "overview" ? "Whole world, tap to zoom in" : want.mode === "follow" ? "Following you" : "Drag to move"));
  }
  function say(text) {
    hint = text;
    clearTimeout(hintTimer);
    hintTimer = setTimeout(() => { hint = ""; info(); }, 4000);
    info();
  }

  function paintIcon(group, id, p, size, color) {
    const icon = hooks.icon(group, id);
    if (icon && icon.complete && icon.naturalWidth) {
      const s = size / Math.max(icon.naturalWidth, icon.naturalHeight);
      context.drawImage(icon, p.x - (icon.naturalWidth * s) / 2, p.y - (icon.naturalHeight * s) / 2, icon.naturalWidth * s, icon.naturalHeight * s);
      return;
    }
    context.beginPath();
    context.arc(p.x, p.y, size / 4, 0, 7);
    context.fillStyle = color;
    context.fill();
    context.stroke();
  }
  let queued = false;
  function draw() {
    if (queued) return;
    queued = true;
    requestAnimationFrame(() => { queued = false; paint(); });
  }
  function paint() {
    const u = unit();
    context.imageSmoothingEnabled = false;
    context.fillStyle = "#0c1114";
    context.fillRect(0, 0, canvas.width, canvas.height);
    if (!view) return;
    const t = target();
    context.drawImage(frame, t.x, t.y, t.w, t.h);
    context.lineWidth = 0.4 * u;
    context.strokeStyle = "#000";
    for (const npc of npcs) {
      const p = toScreen(npc.x, npc.y, t), place = ["spawn", "bed", "death"].indexOf(npc.kind);
      if (place >= 0) paintIcon("ui", place, p, 4 * u, npc.kind === "death" ? "#d9534f" : "#f3de87");
      else paintIcon(npc.kind === "boss" ? "boss" : "town", npc.head, p, (npc.kind === "boss" ? 5.5 : 4.5) * u, npc.kind === "boss" ? "#d9534f" : "#9fd36f");
      if (npc.kind === "boss" && npc.lifeMax > 0) {
        context.fillStyle = "#000c";
        context.fillRect(p.x - 3 * u, p.y + 3.2 * u, 6 * u, 0.8 * u);
        context.fillStyle = "#d9534f";
        context.fillRect(p.x - 3 * u, p.y + 3.2 * u, 6 * u * clamp(npc.life / npc.lifeMax, 0, 1), 0.8 * u);
      }
    }
    // A mark outside the view becomes an arrow on the edge.
    context.font = "700 " + 2.6 * u + "px Terraria, Roboto, sans-serif";
    marks.forEach((mark, i) => {
      const p = toScreen(mark.x, mark.y, t), edge = 2.5 * u, r = (i === chosen ? 1.7 : 1.3) * u;
      const cx = canvas.width / 2, cy = canvas.height / 2;
      context.fillStyle = i === chosen ? "#ff7a59" : "#59c3ff";
      context.save();
      if (p.x >= edge && p.y >= edge && p.x <= canvas.width - edge && p.y <= canvas.height - edge) {
        context.translate(p.x, p.y);
        context.beginPath();
        context.moveTo(0, -r); context.lineTo(r, 0); context.lineTo(0, r); context.lineTo(-r, 0); context.closePath();
        context.stroke(); context.fill();
        context.strokeText(i + 1, r, -r); context.fillText(i + 1, r, -r);
      } else {
        const dx = p.x - cx, dy = p.y - cy, k = Math.min(dx ? (cx - edge) / Math.abs(dx) : 1e9, dy ? (cy - edge) / Math.abs(dy) : 1e9);
        context.translate(cx + dx * k, cy + dy * k);
        context.rotate(Math.atan2(dy, dx));
        context.beginPath();
        context.moveTo(1.5 * r, 0); context.lineTo(-r, r); context.lineTo(-r, -r); context.closePath();
        context.stroke(); context.fill();
      }
      context.restore();
    });
    const me = toScreen(player.x, player.y, t);
    context.beginPath();
    context.arc(me.x, me.y, 1.1 * u, 0, 7);
    context.fillStyle = "#f3de87";
    context.fill();
    context.stroke();
  }

  function rgb(text, w, h) {
    const raw = atob(text);
    if (raw.length !== w * h * 3) return null;
    const image = new ImageData(w, h), out = image.data;
    for (let i = 0, o = 0; i < raw.length; o += 4) {
      out[o] = raw.charCodeAt(i++); out[o + 1] = raw.charCodeAt(i++); out[o + 2] = raw.charCodeAt(i++); out[o + 3] = 255;
    }
    return image;
  }
  function accept(m) {
    if (m.seq < seq || !(m.width > 0 && m.height > 0 && m.width <= 128 && m.height <= 128)) return;
    if (!(m.detailWidth > 0 && m.detailHeight > 0 && m.detailWidth <= 1024 && m.detailHeight <= 1024)) return;
    const image = rgb(m.pixels, m.width, m.height);
    if (!image) return;
    const small = document.createElement("canvas");
    small.width = m.width; small.height = m.height;
    small.getContext("2d").putImageData(image, 0, 0);
    frame.width = m.detailWidth; frame.height = m.detailHeight;
    pixels.imageSmoothingEnabled = false;
    pixels.drawImage(small, 0, 0, frame.width, frame.height);
    view = m;
    player = { x: m.playerX, y: m.playerY };
    want.step = m.step;
    if (m.mode === "overview") { want.x = m.worldWidth / 2; want.y = m.worldHeight / 2; }
    if (!points.size && m.seq >= shiftSeq) settle();
    info();
    draw();
  }
  function patch(m) {
    if (!view || m.generation !== view.generation || m.patchX + m.width > frame.width || m.patchY + m.height > frame.height) return;
    const image = rgb(m.pixels, m.width, m.height);
    if (image) { pixels.putImageData(image, m.patchX, m.patchY); draw(); }
  }

  const points = new Map();
  let start = null, moved = false, hold = 0;
  const at = (event) => {
    const box = canvas.getBoundingClientRect();
    return { x: ((event.clientX - box.left) * canvas.width) / box.width, y: ((event.clientY - box.top) * canvas.height) / box.height };
  };
  const middle = () => {
    const all = [...points.values()], a = all[0], b = all[1] || a;
    return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2, gap: Math.hypot(a.x - b.x, a.y - b.y) };
  };
  canvas.addEventListener("pointerdown", (event) => {
    if (!view || points.size > 1) return;
    canvas.setPointerCapture(event.pointerId);
    points.set(event.pointerId, at(event));
    clearTimeout(hold);
    if (points.size === 1) {
      settle();
      moved = false;
      hold = setTimeout(() => {
        const p = toWorld(start.x, start.y, target());
        moved = true;
        hooks.send("map_tile", { requestId: hooks.nextId(), x: Math.floor(p.x), y: Math.floor(p.y) });
        hooks.haptic();
      }, 600);
    } else moved = true;
    start = middle();
  });
  canvas.addEventListener("pointermove", (event) => {
    if (!points.has(event.pointerId)) return;
    points.set(event.pointerId, at(event));
    const now = middle();
    if (points.size === 1 && !moved && Math.hypot(now.x - start.x, now.y - start.y) < 1.5 * unit()) return;
    clearTimeout(hold);
    moved = true;
    if (points.size === 1 && want.mode === "overview") return;
    shift = { x: now.x - start.x, y: now.y - start.y, scale: points.size > 1 && start.gap > 0 ? clamp(now.gap / start.gap, 0.25, 4) : 1, cx: start.x, cy: start.y };
    draw();
  });
  function release(event, cancelled) {
    if (!points.has(event.pointerId)) return;
    const pinched = points.size > 1;
    points.clear();
    clearTimeout(hold);
    if (cancelled) { settle(); draw(); return; }
    if (!moved) { tap(at(event)); return; }
    if (!shift.x && !shift.y && shift.scale === 1) return;
    const step = pinched ? clamp(view.step / shift.scale, 1, 128) : view.step;
    if (pinched && step >= worldStep()) { settle(); request("overview", 0, 0, view.step); draw(); return; }
    const center = toWorld(canvas.width / 2, canvas.height / 2, target());
    request("manual", center.x, center.y, step);
    shiftSeq = seq;
    info();
  }
  canvas.addEventListener("pointerup", (event) => release(event, false));
  canvas.addEventListener("pointercancel", (event) => release(event, true));

  function tap(p) {
    const t = target(), near = (thing) => { const q = toScreen(thing.x, thing.y, t); return Math.hypot(q.x - p.x, q.y - p.y) < 3.5 * unit(); };
    const mark = marks.findIndex(near), npc = npcs.find(near);
    if (mark >= 0) chosen = mark === chosen ? -1 : mark;
    else if (npc) say(npc.name + (npc.kind === "boss" ? ": " + npc.life + " / " + npc.lifeMax : ""));
    else if (want.mode === "overview") {
      const at = toWorld(p.x, p.y, t);
      request("manual", at.x, at.y, view.step / 4);
    }
    info(); hooks.changed(); draw();
  }
  const saveMarks = () => { try { localStorage.setItem("marks:" + world, JSON.stringify(marks)); } catch (_) { /* storage is optional */ } };

  return {
    accept, patch, draw,
    npcs(list) { npcs = list; draw(); },
    position(m) { player = { x: m.playerX, y: m.playerY }; if (active) { if (marks[chosen]) info(); draw(); } },
    tile(m) { say(!m.explored ? "Not explored yet" : m.name || "Nothing there"); },
    /** Starts or stops the game's map work; asking again after a reconnect restores the view. */
    show(on) {
      active = on;
      if (on) {
        const box = canvas.getBoundingClientRect(), k = window.devicePixelRatio || 1;
        canvas.width = Math.max(1, Math.round(box.width * k)); canvas.height = Math.max(1, Math.round(box.height * k));
        info(); draw();
      }
      if (on || seq) ask();
    },
    // The game ignores a request whose number is not higher than the last one, so seq keeps counting.
    reset() { view = null; npcs = []; shiftSeq = 0; points.clear(); clearTimeout(hold); settle(); want = { mode: "follow", x: 0, y: 0, step: 2 }; },
    setWorld(id) {
      if (id === world) return;
      world = id; marks = []; chosen = -1;
      try { marks = (JSON.parse(localStorage.getItem("marks:" + id)) || []).filter((m) => m && Number.isFinite(m.x) && Number.isFinite(m.y)).slice(0, MAX_MARKS); } catch (_) { /* none kept */ }
    },
    follow() { request("follow", player.x, player.y, want.mode === "overview" ? 2 : want.step); info(); },
    overview() { request("overview", 0, 0, want.step); info(); },
    zoom(closer) {
      if (!view) return;
      const step = closer ? view.step / 2 : view.step * 2;
      if (!closer && step >= worldStep()) return this.overview();
      const c = want.mode === "manual" ? want : player;
      request(want.mode === "follow" ? "follow" : "manual", c.x, c.y, step);
    },
    mark() {
      if (marks[chosen]) { marks.splice(chosen, 1); chosen = -1; }
      else if (marks.length < MAX_MARKS) { marks.push({ x: player.x, y: player.y }); say("Marked where you stand"); }
      saveMarks(); info(); draw();
    },
    get marked() { return !!marks[chosen]; },
  };
};

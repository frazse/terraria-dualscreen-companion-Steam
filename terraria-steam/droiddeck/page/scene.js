/** What is behind the panel: the game's own backgrounds for where the player stands, with its light and weather. */
window.createScene = function (root, picture) {
  "use strict";
  // Sky above and below, for the time before the pictures arrive and where a place has none.
  const SKY = { forest: ["#5fa4e8", "#bfe3ff"], snow: ["#9cc4ee", "#e8f4ff"], jungle: ["#4fb06a", "#c2f0a0"], corruption: ["#3a2a58", "#7a5aa0"],
    crimson: ["#5a1018", "#a8383a"], hallow: ["#8ec6ff", "#ffd0f0"], desert: ["#7ab8e8", "#f4e2a8"], ocean: ["#6ab0f0", "#cdeeff"],
    mushroom: ["#0a1a3a", "#1a3a6a"], underworld: ["#200808", "#b02808"], dungeon: ["#0c1230", "#2a3a6a"], space: ["#02030c", "#0c1448"],
    underground: ["#2a2018", "#54402c"], caverns: ["#1c1c24", "#3c3c4c"] };
  // Sheets with four frames; the first one is shown.
  const SHEETS = { bg: [219, 220, 221, 235, 271, 272, 273, 281, 302, 303, 305, 307, 309, 311, 313, 315, 317, 326, 337, 338, 341], under: [1, 6, 7, 8, 13] };
  const node = (cls) => { const n = document.createElement("div"); n.className = cls; root.append(n); return n; };
  const sky = node("sky"), stars = node("stars"), scenery = node("scenery"), shade = node("shade"), weather = node("weather"), flash = node("flash");
  const cut = new Map();
  let shown = "", layers = [];

  function image(group, id) {
    const key = group + id;
    if (cut.has(key)) return cut.get(key);
    const source = picture(group, id);
    if (!source || !source.complete || !source.naturalWidth) return null;
    let result = { url: source.src, w: source.naturalWidth, h: source.naturalHeight };
    if (SHEETS[group].includes(id)) {
      const canvas = document.createElement("canvas");
      canvas.width = result.w / 2; canvas.height = result.h / 2;
      canvas.getContext("2d").drawImage(source, 0, 0);
      result = { url: canvas.toDataURL(), w: canvas.width, h: canvas.height };
    }
    cut.set(key, result);
    return result;
  }
  function build(env, group, pictures) {
    const old = [...scenery.children];
    for (const layer of old) { layer.style.opacity = 0; setTimeout(() => layer.remove(), 900); }
    const height = innerHeight, cave = env.deep && group === "bg";
    layers = pictures.filter((p) => !cave || p.h > 8).map((p, i) => {
      // Pictures come at half size. Caves are a small tile; the rest are panoramas standing on the lower edge.
      const scale = cave ? (height / 1080) * 5 : group === "under" ? (height / 858) * 2 : (height / 1080) * 2.3;
      const w = Math.round(p.w * scale), h = Math.round(p.h * scale), layer = document.createElement("div");
      layer.style.cssText = "background-image:url(" + p.url + ");background-size:" + w + "px " + h + "px;width:" + (innerWidth + w) + "px;opacity:0;"
        + (cave ? "top:0;height:" + (height + h) + "px" : "height:" + h + "px;top:" + (group === "under" ? (height - h) / 2 : height - h + height * 0.04) + "px");
      scenery.append(layer);
      requestAnimationFrame(() => requestAnimationFrame(() => { layer.style.opacity = 1; }));
      return { layer, w, h, cave, speed: scale * (cave ? 1.4 : [0.4, 0.9, 1.6][Math.min(2, i)]), depth: 0.4 + 0.3 * Math.min(2, i), x: 0, y: 0 };
    });
  }
  function move(tileX, tileY, surface) {
    for (const l of layers) {
      const x = (((tileX * l.speed) % l.w) + l.w) % l.w;
      const y = l.cave ? (((tileY * l.speed) % l.h) + l.h) % l.h : -Math.max(-0.04, Math.min(0.12, (tileY - surface) / 400)) * innerHeight * l.depth;
      // Past the end of the picture it starts over, which must not be seen as a slide back.
      const jump = Math.abs(x - l.x) > l.w / 2 || (l.cave && Math.abs(y - l.y) > l.h / 2);
      l.layer.style.transition = jump ? "opacity .8s" : "opacity .8s, transform .3s linear";
      l.layer.style.transform = "translate(" + -x + "px," + -y + "px)";
      l.x = x; l.y = y;
    }
  }
  return {
    update(state) {
      const env = state.env;
      if (!env) return;
      const group = env.zone === "underworld" ? "under" : "bg", ids = env.layers || [];
      const colours = SKY[env.zone] || SKY.forest;
      sky.style.background = "linear-gradient(" + colours[0] + "," + colours[1] + ")";
      const ready = ids.map((id) => image(group, id)), key = group + ids.join() + env.deep + innerWidth;
      if (key !== shown && ready.every(Boolean)) { shown = key; build(env, group, ready); }
      move(state.tileX, state.tileY, env.surface || 0);
      // Full light at noon, warm at the ends of the day, blue at night.
      const t = Math.max(0, Math.min(1, env.time || 0)), arc = Math.sin(Math.PI * t), open = !env.deep && env.zone !== "space";
      const dusk = env.day ? Math.max(0, 1 - Math.min(t, 1 - t) / 0.12) : 0;
      shade.style.background = !open ? "rgba(0,0,0,.3)" : env.day ? "rgba(70,30,20," + (0.1 + 0.4 * dusk) + ")" : "rgba(4,8,36," + (0.72 - 0.12 * arc) + ")";
      stars.style.opacity = env.zone === "space" || (open && !env.day) ? 1 : 0;
      weather.className = "weather " + (env.zone === "underworld" ? "embers" : !open ? "" : env.rain ? (env.snow ? "snow" : "rain") : "");
      flash.style.opacity = open ? Math.min(0.7, env.lightning || 0) : 0;
    },
  };
};

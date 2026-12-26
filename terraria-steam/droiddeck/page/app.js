(function () {
  "use strict";
  const STALE_MS = 4000, TRASH = 59, COINS = 50, AMMO = 54;
  const RARE = { "-1": "#a6a6a6", 1: "#a0baff", 2: "#80e695", 3: "#ffc580", 4: "#ff9a9a", 5: "#f6a0d4", 6: "#ea9bff",
    7: "#a4f6a4", 8: "#ffe77f", 9: "#76dffc", 10: "#ffb85d", 11: "#ff7777", "-11": "#ffb64c", "-12": "#ffdb72" };
  const FAILED = {
    otherheal: "Quick heal would use a different potion first", othermana: "Quick mana would use a different potion first",
    cooldown: "Potion sickness: wait before drinking another", fulllife: "Life is already full", fullmana: "Mana is already full",
    buffsfull: "No room for another buff", maxed: "Terraria will not use that now (already used, or not yet unlocked)",
    single: "A single item cannot be split", locked: "Terraria could not open it (a lock box needs its key)",
    busy: "Busy: finish using the item and empty the cursor", changed: "The item changed, try again", slot: "That slot cannot be used",
  };
  const $ = (id) => document.getElementById(id);
  const icons = new Map(), asked = new Map();
  let state = null, stateAt = 0, idle = null, link = "waiting";
  let bag = new Map(), trash = null;
  let picked = null, details = null, detailsId = 0, lastId = 0, waiting = 0, waitingTimer = 0;

  function el(tag, cls, text) {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    if (text !== undefined) node.textContent = text;
    return node;
  }
  const list = (value) => (Array.isArray(value) ? value : []);
  const itemAt = (slot) => (slot === TRASH ? trash : bag.get(slot)) || null;
  const can = (action) => list(state && state.itemActions).includes(action);
  const rare = (item) => RARE[item.rare] || "";

  /** Rebuilds a part of the page only when what it shows has changed. */
  const drawn = new Map();
  function draw(target, data, build) {
    const key = JSON.stringify(data);
    if (drawn.get(target) === key) return;
    drawn.set(target, key);
    target.replaceChildren(...build());
  }

  function send(kind, fields) {
    return window.droiddeck.send(JSON.stringify(Object.assign({ version: 1, kind }, fields)));
  }

  // The game answers each change with inventory_result; one change at a time.
  function change(kind, fields) {
    if (waiting) return;
    const id = ++lastId;
    if (!send(kind, Object.assign({ requestId: id }, fields))) return toast("Not connected to the game");
    waiting = id;
    clearTimeout(waitingTimer);
    waitingTimer = setTimeout(() => { if (waiting === id) { waiting = 0; toast("Terraria did not answer"); } }, 1500);
    window.droiddeck.haptic(15);
  }

  function icon(group, id) {
    const key = group + id;
    if (!icons.has(key)) return null;
    const img = el("img");
    img.src = icons.get(key);
    img.alt = "";
    return img;
  }

  /** Asks for the pictures that are missing; asks again if one never came. */
  function askIcons() {
    const now = performance.now(), want = { item: [], buff: [] };
    const need = (group, id) => {
      const key = group + id;
      if (icons.has(key) || now - (asked.get(key) || -1e9) < 8000) return;
      asked.set(key, now);
      want[group].push(id);
    };
    for (const item of bag.values()) need("item", item.type);
    if (trash) need("item", trash.type);
    for (const buff of list(state && state.buffDetails)) need("buff", buff.type);
    if (want.item.length || want.buff.length) send("icons", want);
  }

  function addIcon(m) {
    if (!(m.width > 0 && m.height > 0 && m.width * m.height <= 131072)) return;
    const raw = atob(m.pixels), canvas = el("canvas");
    if (raw.length !== m.width * m.height * 4) return;
    canvas.width = m.width;
    canvas.height = m.height;
    const context = canvas.getContext("2d"), image = context.createImageData(m.width, m.height), out = image.data;
    for (let i = 0; i < out.length; i += 4) {
      const a = raw.charCodeAt(i + 3);
      for (let c = 0; c < 3; c++) out[i + c] = a ? Math.min(255, Math.round((raw.charCodeAt(i + c) * 255) / a)) : 0;
      out[i + 3] = a;
    }
    context.putImageData(image, 0, 0);
    icons.set(m.group + m.id, canvas.toDataURL());
  }

  function slotNode(slot) {
    const item = itemAt(slot), node = el("div", "slot" + (slot < 10 ? " hot" : ""));
    node.dataset.slot = slot;
    if (state && slot === state.selected) node.classList.add("selected");
    if (picked && picked.slot === slot) node.classList.add("picked");
    if (item) {
      if (rare(item)) node.style.setProperty("--rare", rare(item));
      node.append(icon("item", item.type) || el("div", "name", item.name));
      if (item.stack > 1) node.append(el("div", "count", item.stack));
      if (item.favorite) node.append(el("div", "fav", "★"));
    } else if (slot >= COINS) node.append(el("div", "hint", slot === TRASH ? "Trash" : slot < AMMO ? "Coins" : "Ammo"));
    if (slot < 10) node.append(el("div", "key", (slot + 1) % 10));
    return node;
  }

  function drawGrid(target, slots) {
    const data = slots.map((slot) => {
      const item = itemAt(slot);
      return [item, item && icons.has("item" + item.type), state && state.selected === slot, picked && picked.slot === slot];
    });
    draw(target, data, () => slots.map(slotNode));
  }

  function bar(id, value, max, label) {
    const node = $(id), share = max > 0 ? Math.max(0, Math.min(1, value / max)) : 0;
    node.firstElementChild.style.width = 100 * share + "%";
    node.lastElementChild.textContent = label;
  }

  function button(text, press) {
    const node = el("button", "", text);
    node.addEventListener("click", press);
    return node;
  }

  function detailLines() {
    if (!details) return [el("div", "stats", "…")];
    if (details.changed) return [el("div", "stats", "The item in this slot changed.")];
    const stats = [], rows = [];
    const add = (key, text) => { if (details[key] > 0) stats.push(text.replace("#", details[key])); };
    add("damage", "# base damage"); add("defense", "# defense"); add("mana", "# mana cost");
    add("healLife", "Restores # life"); add("healMana", "Restores # mana");
    add("pick", "#% pickaxe power"); add("axe", "#% axe power"); add("hammer", "#% hammer power");
    if (details.accessory) stats.push("Accessory");
    if (details.material) stats.push("Material");
    if (details.consumable) stats.push("Consumable");
    if (stats.length) rows.push(el("div", "stats", stats.join(" · ")));
    for (const line of list(details.prefix)) rows.push(el("div", line.good ? "good" : "bad", line.text));
    for (const line of list(details.lines)) rows.push(el("div", "", line));
    return rows;
  }

  function drawCard() {
    const item = picked && itemAt(picked.slot);
    draw($("card"), [picked, item, details, state && state.itemActions], () => {
      const text = el("div"), actions = el("div");
      text.id = "text";
      actions.id = "actions";
      if (!item) {
        text.append(el("div", "stats", "Tap an item to see what it does. Drag it to move it; drop it on Trash to throw it away."));
        if (can("sort")) actions.append(button("Sort", () => change("item_action", { action: "sort" })));
        if (can("stack_nearby")) actions.append(button("Stack to nearby chests", () => change("item_action", { action: "stack_nearby" })));
        return [text, actions];
      }
      const slot = picked.slot, type = item.type;
      if (rare(item)) text.style.setProperty("--rare", rare(item));
      text.append(el("b", "", item.name + (item.stack > 1 ? " ×" + item.stack : "")), ...detailLines());
      const act = (action) => () => change("item_action", { action, slot, type });
      if (slot !== TRASH) {
        const use = { open: "Open", upgrade: "Use", heal: "Drink", mana: "Drink", buff: "Use" }[item.use];
        if (use && can("use")) actions.append(button(use, act("use")));
        if (item.equip && state.equipControl) actions.append(button("Equip", () => change("inventory_equip", { slot, type })));
        if (can("favorite")) actions.append(button(item.favorite ? "Unfavourite" : "Favourite", act("favorite")));
        if (can("split") && item.stack > 1) actions.append(button("Split", act("split")));
        if (can("drop") && !item.favorite) actions.append(button("Drop", act("drop")));
        if (state.trashControl && !item.favorite) actions.append(button("Trash", () => moveItem(slot, TRASH)));
      }
      actions.append(button("Close", () => pick(null)));
      return [text, actions];
    });
  }

  function render() {
    $("wait").textContent = link === "port_busy" ? "Another app is using this companion's port."
      : idle ? (idle.multiplayer ? "The companion works in single-player worlds." : "Enter a world to see your inventory.")
      : state ? "" : "Waiting for Terraria";
    if (!state) return;
    bar("health", state.health, state.maxHealth, state.dead ? "You died" : state.health + " / " + state.maxHealth);
    bar("mana", state.mana, state.maxMana, state.mana + " / " + state.maxMana);
    $("defense").textContent = "Defense " + state.defense;
    const buffs = list(state.buffDetails);
    draw($("buffs"), buffs.map((b) => [b.type, icons.has("buff" + b.type)]), () => buffs.map((b) => {
      const node = el("div", "buff");
      node.append(icon("buff", b.type) || b.name);
      node.addEventListener("click", () => toast(b.name));
      return node;
    }));
    const range = (from, to) => Array.from({ length: to - from }, (_, i) => from + i);
    drawGrid($("bag"), range(0, COINS));
    drawGrid($("side"), range(COINS, 58).concat(state.trashControl ? [TRASH] : []));
    drawCard();
  }

  let queued = false;
  function schedule() {
    if (queued) return;
    queued = true;
    requestAnimationFrame(() => { queued = false; render(); });
  }

  let toastTimer = 0;
  function toast(text) {
    $("toast").textContent = text;
    $("toast").hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { $("toast").hidden = true; }, 2500);
  }

  function pick(slot) {
    const item = slot === null ? null : itemAt(slot);
    picked = item ? { slot, type: item.type } : null;
    details = null;
    if (item && slot !== TRASH) {
      detailsId = ++lastId;
      send("item_inspect", { requestId: detailsId, container: "inventory", slot, type: item.type, name: item.name });
    } else if (item) details = {};
    schedule();
  }

  function moveItem(from, to) {
    const source = itemAt(from), target = itemAt(to);
    if (!source || from === to) return;
    if (to === TRASH) change("inventory_trash", { slot: from, type: source.type, trashType: target ? target.type : 0 });
    else change("inventory_move", { from, to, fromType: source.type, toType: target ? target.type : 0 });
  }

  function tap(slot) {
    if (slot < 10 && state.hotbarControl) {
      send("hotbar_select", { slot, requestId: ++lastId });
      window.droiddeck.haptic(15);
    }
    pick(picked && picked.slot === slot ? null : slot);
  }

  // Tap or drag on the slots. The grid is rebuilt while the game runs, so only slot numbers are kept.
  let drag = null;
  const slotUnder = (x, y) => {
    const node = document.elementFromPoint(x, y), slot = node && node.closest(".slot");
    return slot ? Number(slot.dataset.slot) : null;
  };
  function markDrag() {
    for (const node of document.querySelectorAll(".slot")) {
      const slot = Number(node.dataset.slot), moving = drag && drag.moving;
      node.classList.toggle("dragged", !!moving && slot === drag.from);
      node.classList.toggle("over", !!moving && slot === drag.over && slot !== drag.from);
    }
    $("ghost").hidden = !(drag && drag.moving);
  }
  $("view").addEventListener("pointerdown", (event) => {
    if (drag || !state) return;
    const from = slotUnder(event.clientX, event.clientY);
    if (from === null) return;
    drag = { from, id: event.pointerId, x: event.clientX, y: event.clientY, moving: false, over: from };
    $("view").setPointerCapture(event.pointerId);
  });
  $("view").addEventListener("pointermove", (event) => {
    if (!drag || event.pointerId !== drag.id) return;
    if (!drag.moving) {
      const far = Math.hypot(event.clientX - drag.x, event.clientY - drag.y) > Math.min(innerWidth, innerHeight) * 0.025;
      const item = itemAt(drag.from);
      if (!far || !item) return;
      drag.moving = true;
      $("ghost").replaceChildren(icon("item", item.type) || item.name);
      window.droiddeck.haptic(10);
    }
    drag.over = slotUnder(event.clientX, event.clientY);
    $("ghost").style.transform = "translate(" + event.clientX + "px," + event.clientY + "px)";
    markDrag();
  });
  function drop(event, cancelled) {
    if (!drag || event.pointerId !== drag.id) return;
    const done = drag;
    drag = null;
    markDrag();
    if (cancelled || !state) return;
    if (!done.moving) {
      if (slotUnder(event.clientX, event.clientY) === done.from) tap(done.from);
    } else if (done.over !== null) moveItem(done.from, done.over);
  }
  $("view").addEventListener("pointerup", (event) => drop(event, false));
  $("view").addEventListener("pointercancel", (event) => drop(event, true));

  function result(m) {
    if (m.requestId !== waiting) return;
    waiting = 0;
    if (m.ok) return;
    toast(m.reason === "full" ? (m.action === "split" ? "No empty slot for the split stack" : "No room in the inventory")
      : m.reason === "favorite" ? "Favourite items stay where they are"
      : m.reason === "rules" ? (m.action === "move" ? "That item does not go there" : m.action === "equip" ? "Terraria could not equip that item" : "Terraria cannot use that item now")
      : FAILED[m.reason] || "Terraria refused that");
  }

  function clear() {
    state = null; bag = new Map(); trash = null; picked = null; details = null; waiting = 0;
    asked.clear();
  }

  function receive(line) {
    let m;
    try { m = JSON.parse(line); } catch (_) { return; }
    if (!m || m.version !== 1) return;
    if (m.kind === "state") {
      state = m; idle = null; stateAt = performance.now();
      if (Array.isArray(m.inventory)) bag = new Map(m.inventory.map((item) => [item.slot, item]));
      if (Array.isArray(m.trash)) trash = m.trash[0] || null;
      const item = picked && itemAt(picked.slot);
      if (picked && (!item || item.type !== picked.type)) { picked = null; details = null; }
      askIcons();
    } else if (m.kind === "idle") {
      clear(); idle = m; stateAt = performance.now();
    } else if (m.kind === "icon") addIcon(m);
    else if (m.kind === "item_details") { if (m.requestId === detailsId && picked) details = m; }
    else if (m.kind === "inventory_result") result(m);
    else if (m.kind === "hotbar_result") { if (!m.allowed) toast("Terraria is still using the current item"); }
    else return;
    schedule();
  }

  window.droiddeck.onMessage(receive);
  window.droiddeck.onStatus((status) => {
    link = status;
    if (status !== "connected") { clear(); idle = null; }
    schedule();
  });
  setInterval(() => {
    if ((state || idle) && performance.now() - stateAt > STALE_MS) { clear(); idle = null; schedule(); }
  }, 500);
  render();
})();

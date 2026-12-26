(function () {
  "use strict";
  const STALE_MS = 4000, TRASH = 59, COINS = 50, AMMO = 54, HOLD_MS = 450, EDGE_MS = 330;
  const RARE = { "-13": "#ff9a00", "-12": "#ffdb72", "-11": "#ffaf00", "-1": "#a6a6a6", 1: "#9696ff", 2: "#96ff96", 3: "#ffc896", 4: "#ff9696", 5: "#ff96ff", 6: "#d2a0ff",
    7: "#96ff0a", 8: "#ffff0a", 9: "#05c8ff", 10: "#ff2864", 11: "#b428ff" };
  const FAILED = {
    otherheal: "Quick heal would use a different potion first", othermana: "Quick mana would use a different potion first",
    cooldown: "Potion sickness: wait before drinking another", fulllife: "Life is already full", fullmana: "Mana is already full",
    buffsfull: "No room for another buff", maxed: "Terraria will not use that now (already used, or not yet unlocked)",
    single: "A single item cannot be split", locked: "Terraria could not open it (a lock box needs its key)",
    busy: "Busy: finish using the item and empty the cursor", changed: "That just changed, try again", slot: "That slot cannot be used",
    missing: "Missing materials or crafting station", chestfull: "The chest is full", closed: "It is no longer open", long: "That message is too long",
    money: "Not enough money", far: "Too far away", favorite: "Favourite items stay where they are",
  };
  const REFUSED = { move: "That item does not go there", equip: "Terraria could not equip that item", sell: "The shop will not buy that",
    loadout: "Cannot switch loadouts right now", buff: "Terraria kept that buff" };
  const TABS = { items: ["Inventory", 48], gear: ["Equipment", 90], craft: ["Craft", 36], map: ["Map", 393], people: ["People", 267], chest: ["Chest", 306], talk: ["Nearby", 73] };
  const KINDS = [["All", 48], ["Weapons", 3507], ["Tools", 3509], ["Armor", 90], ["Potions", 28], ["Blocks", 2]];
  const GEAR = ["Head", "Body", "Legs"], PETS = ["Pet", "Light pet", "Minecart", "Mount", "Hook"];
  // Positions in the game side's list of interface pictures.
  const UI = { heart: 3, goldheart: 4, star: 5, blue: 6, red: 7, green: 8, starred: 13, teal: 14, yellow: 15, trash: 16 };
  const PLATES = { blue: "blue", red: "red", green: "green", starred: "star", teal: "teal", yellow: "yellow" };
  const $ = (id) => document.getElementById(id);
  const range = (from, to) => Array.from({ length: Math.max(0, to - from) }, (_, i) => from + i);
  const list = (value) => (Array.isArray(value) ? value : []);
  const keep = {
    get(key, fallback) { try { return localStorage.getItem(key) || fallback; } catch (_) { return fallback; } },
    set(key, value) { try { localStorage.setItem(key, value); } catch (_) { /* storage is optional */ } },
  };

  const icons = new Map(), asked = new Map();
  let state = null, stateAt = 0, idle = null, link = "waiting";
  // What each box of slots holds, by slot number.
  let boxes = {}, chestSize = 40, hidden = [], locked = [], extras = {};
  let tab = keep.get("tab", "items"), tabBefore = "items", openChest = -1, talker = -1;
  let kind = 0, search = "", hearts = keep.get("hearts", "") === "1", wantHud = keep.get("hud", "hide");
  let craftPart = "recipes", recipes = null, recipeId = 0, recipe = null, recipeSearch = "", crafting = false, craftedAt = 0;
  let banners = null, bannersId = 0, guide = null, guideId = 0, guideSearch = "", found = null, foundId = 0;
  let peoplePart = "town", people = null, peopleId = 0, room = null, roomId = 0;
  let beasts = null, beastsId = 0, beastKind = "all", habitat = "", beastSearch = "";
  let sheet = null, tip = null, lastId = 0, waiting = 0, waitingFor = null, waitingTimer = 0;
  let chat = null, chatId = 0, chatLines = [], chatText = "", emotes = null, emotesId = 0, keys = null;
  if (!TABS[tab] || tab === "chest" || tab === "talk") tab = "items";

  function el(tag, cls, ...children) {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    node.append(...children.filter((c) => c !== null && c !== undefined && c !== ""));
    return node;
  }
  const itemAt = (box, slot) => (boxes[box] && boxes[box].get(slot)) || null;
  const can = (action) => list(state && state.itemActions).includes(action);
  const rare = (item) => RARE[item.rare] || "#fff";
  /** The game's chat colour and item tags, reduced to their text. */
  const plain = (text) => String(text || "").replace(/\[c\/[0-9a-fA-F]+:([^\]]*)\]/g, "$1").replace(/\[i[^\]]*:\d+\]/g, "").trim();
  function coins(copper) {
    const parts = [[1000000, "platinum"], [10000, "gold"], [100, "silver"], [1, "copper"]].map(([size, name]) => {
      const count = Math.floor(copper / size);
      copper -= count * size;
      return count ? count + " " + name : "";
    });
    return parts.filter(Boolean).join(" ") || "nothing";
  }
  const lasts = (seconds) => (seconds >= 3600 ? Math.round(seconds / 3600) + "h" : seconds >= 60 ? Math.round(seconds / 60) + "m" : seconds + "s");

  /** Rebuilds a part of the page only when what it shows has changed. */
  const drawn = new Map();
  function draw(target, data, build) {
    const key = JSON.stringify(data);
    if (drawn.get(target) === key) return;
    drawn.set(target, key);
    const scroll = target.scrollTop;
    target.replaceChildren(...build());
    target.scrollTop = scroll;
  }

  const buzz = (ms) => window.droiddeck.haptic(ms);
  const send = (what, fields) => window.droiddeck.send(JSON.stringify(Object.assign({ version: 1, kind: what }, fields)));
  const ask = (what, fields) => { const id = ++lastId; send(what, Object.assign({ requestId: id }, fields)); return id; };
  const sound = (name) => send("ui_sound", { sound: name });
  // The game answers each change with inventory_result; one change at a time.
  function change(what, fields, then) {
    if (waiting) return;
    const id = ++lastId;
    if (!send(what, Object.assign({ requestId: id }, fields))) return toast("Not connected to the game");
    waiting = id; waitingFor = then || null;
    clearTimeout(waitingTimer);
    waitingTimer = setTimeout(() => { if (waiting === id) { waiting = 0; crafting = false; toast("Terraria did not answer"); } }, 1500);
    buzz(15);
  }
  let toastTimer = 0;
  function toast(text) {
    $("toast").textContent = text;
    $("toast").hidden = false;
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => { $("toast").hidden = true; }, 2500);
  }

  /* Pictures. Each comes from the running game the first time it is needed. */
  let wanted = {}, wantedTimer = 0;
  function want(group, id) {
    const key = group + id, now = performance.now();
    if (icons.has(key) || now - (asked.get(key) || -1e9) < 8000) return;
    asked.set(key, now);
    (wanted[group] = wanted[group] || []).push(id);
    if (!wantedTimer) wantedTimer = setTimeout(() => {
      wantedTimer = 0;
      for (const g of Object.keys(wanted)) while (wanted[g].length) send("icons", { [g]: wanted[g].splice(0, 200) });
    }, 0);
  }
  const has = (group, id) => { want(group, id); return icons.has(group + id); };
  function icon(group, id, cls) {
    if (!has(group, id)) return null;
    const img = el("img", cls);
    img.src = icons.get(group + id).src;
    return img;
  }
  function addIcon(m) {
    const picture = new Image(), key = m.group + m.id;
    picture.onload = () => {
      icons.set(key, picture);
      for (const name in PLATES) if (m.group === "ui" && UI[name] === m.id) document.documentElement.style.setProperty("--" + PLATES[name], "url(" + picture.src + ")");
      if (Object.keys(PLATES).every((name) => icons.has("ui" + UI[name]))) document.body.classList.add("art");
      for (const img of document.querySelectorAll('img[data-icon="' + key + '"]')) img.src = picture.src;
      map.draw(); schedule();
    };
    picture.src = "data:image/png;base64," + m.png;
  }
  const scene = window.createScene($("scene"), (group, id) => { want(group, id); return icons.get(group + id); });
  let fontAsked = -1e9, fontReady = false;
  function askBasics() {
    for (const name of Object.values(UI)) want("ui", name);
    if (!fontReady && performance.now() - fontAsked > 8000) { fontAsked = performance.now(); send("font", {}); }
  }

  /* Slots */
  function hint(box, slot) {
    if (box === "miscEquips") return PETS[slot];
    if (box === "miscDyes" || box === "dye") return "Dye";
    if (box === "armor") return slot >= 10 ? "Vanity" : slot < 3 ? GEAR[slot] : locked.includes(slot) ? "Locked" : "Accessory";
    return box !== "inventory" || slot < COINS ? "" : slot === TRASH ? "Trash" : slot < AMMO ? "Coin" : "Ammo";
  }
  const EYE = '<path d="M2 12Q12 3 22 12Q12 21 2 12Z"/><circle cx="12" cy="12" r="3"/>';
  function slotNode(box, slot) {
    const item = itemAt(box, slot), bag = box === "inventory", node = el("div", "slot");
    node.dataset.box = box;
    node.dataset.slot = slot;
    const mark = (cls, on) => { if (on) node.classList.add(cls); };
    mark("selected", bag && slot === state.selected);
    mark("armor", box === "armor" && slot < 10); mark("vanity", box === "armor" && slot >= 10);
    mark("dye", box === "dye" || box === "miscDyes" || box === "miscEquips"); mark("trash", bag && slot === TRASH); mark("chest", box === "chest");
    mark("locked", box === "armor" && locked.includes(slot % 10));
    mark("star", item && item.favorite); mark("faded", faded(box, slot, item));
    if (item) {
      node.append(icon("item", item.type) || el("div", "name", item.name));
      if (item.stack > 1) node.append(el("div", "count", String(item.stack)));
    } else if (hint(box, slot)) node.append(el("div", "hint", hint(box, slot)));
    if (bag && slot < 10) node.append(el("div", "key", String((slot + 1) % 10)));
    if (box === "armor" && slot > 2 && slot < 10 && item && hidden.length) {
      const eye = document.createElementNS("http://www.w3.org/2000/svg", "svg");
      eye.setAttribute("viewBox", "0 0 24 24");
      eye.setAttribute("class", "eye" + (hidden[slot] ? " off" : ""));
      eye.innerHTML = EYE + (hidden[slot] ? '<path d="M4 21L20 3"/>' : "");
      eye.dataset.eye = slot;
      node.append(eye);
    }
    return node;
  }
  /** Items outside the chosen kind or the search step back, as in the inventory of the original. */
  function faded(box, slot, item) {
    if (tab !== "items" || box !== "inventory" || slot < 10 || slot >= COINS) return false;
    return (kind > 0 && (!item || item.category !== kind)) || (!!search && (!item || !item.name.toLowerCase().includes(search.toLowerCase())));
  }
  function drawGrid(target, cells) {
    const data = cells.map(([box, slot]) => {
      const item = itemAt(box, slot);
      return [box, slot, item, item && has("item", item.type), box === "inventory" && state.selected === slot, faded(box, slot, item),
        box === "armor" && [hidden[slot], locked.includes(slot % 10)]];
    });
    draw(target, data, () => cells.map(([box, slot]) => slotNode(box, slot)));
  }
  const cells = (box, slots) => slots.map((slot) => [box, slot]);

  function button(text, press, cls, picture) {
    const node = el("button", cls, picture ? icon("item", picture) : null, text);
    node.addEventListener("click", () => { sound("tick"); press(); });
    return node;
  }
  const chips = (target, entries, chosen, press) => draw(target, [entries.map(([, , pic]) => pic && has("item", pic)), entries, chosen], () =>
    entries.map(([id, text, pic]) => button(text, () => { press(id); schedule(); }, id === chosen ? "on" : "quiet", pic)));

  /* What an item is and does */
  const between = (value, steps) => steps.find(([limit]) => value <= limit)[1];
  const speed = (t) => between(t, [[8, "Insanely fast"], [20, "Very fast"], [25, "Fast"], [30, "Average"], [35, "Slow"], [45, "Very slow"], [55, "Extremely slow"], [1e9, "Snail"]]) + " speed";
  const push = (k) => between(k, [[0, "No"], [1.5, "Extremely weak"], [3, "Very weak"], [4, "Weak"], [6, "Average"], [7, "Strong"], [9, "Very strong"], [11, "Extremely strong"], [1e9, "Insane"]]) + " knockback";
  function about(details) {
    if (!details) return [el("div", "muted", "...")];
    if (details.changed) return [el("div", "muted", "This has changed.")];
    const s = details.stats || {}, rows = [], add = (when, text, cls) => { if (when) rows.push(el("div", cls, text)); };
    const weapon = s.damage > 0 && !s.ammo;
    add(s.damage > 0, s.damage + (s.style ? " " + s.style : "") + " damage");
    add(weapon && s.crit > 0, s.crit + "% extra critical strike chance");
    add(weapon && s.useTime > 0, speed(s.useTime));
    add(weapon, push(s.knockback));
    add(s.defense > 0, s.defense + " defense");
    add(s.pick > 0, s.pick + "% pickaxe power"); add(s.axe > 0, s.axe + "% axe power"); add(s.hammer > 0, s.hammer + "% hammer power");
    add(s.fishing > 0, s.fishing + "% fishing power"); add(s.bait > 0, s.bait + "% bait power");
    add(s.healLife > 0, "Restores " + s.healLife + " life"); add(s.healMana > 0, "Restores " + s.healMana + " mana");
    add(s.mana > 0, "Uses " + s.mana + " mana");
    add(s.buff && s.consumable, "Gives " + s.buff + (s.buffSeconds > 0 ? " for " + lasts(s.buffSeconds) : ""));
    for (const line of list(details.lines)) add(plain(line), plain(line));
    for (const line of list(details.prefix)) add(true, line.text, line.good ? "good" : "bad");
    const wear = { head: "Worn on the head", body: "Worn on the body", legs: "Worn on the legs", accessory: "Worn as an accessory" }[s.worn];
    add(wear, wear + (s.vanity ? ", for looks only" : ""), "muted");
    const uses = [s.ammo && "Ammo", s.places && "Can be placed", s.material && "Used in recipes", s.consumable && !s.places && "Used up"].filter(Boolean);
    add(uses.length, uses.join(", "), "muted");
    if (!rows.length) add(true, "Nothing special.", "muted");
    return rows;
  }

  /* The window over the page: an item, an effect, a creature or the full list of readings */
  function openSheet(next) {
    sheet = next;
    closeTip();
    sound(next ? "open" : "close");
    schedule();
  }
  function openItem(box, slot) {
    const item = itemAt(box, slot);
    if (!item) return;
    openSheet({ what: "item", box, slot, type: item.type, details: null, sure: 0, id: inspect(box, slot, item) });
  }
  const inspect = (box, slot, item) => (box === "inventory" && slot === TRASH ? 0 : ask("item_inspect", { container: box, slot, type: item.type, name: item.name }));
  function itemButtons(item) {
    const { box, slot } = sheet, type = item.type, all = [], done = () => openSheet(null);
    const act = (action) => () => change("item_action", { action, slot, type }, action === "favorite" ? null : done);
    const add = (when, text, press, cls) => { if (when) all.push(button(text, press, cls)); };
    if (box === "inventory" && slot !== TRASH) {
      const use = { open: "Open", upgrade: "Use", heal: "Drink", mana: "Drink", buff: "Use" }[item.use];
      add(state.shop && !item.favorite, "Sell", () => change("shop_sell", { slot, type }, done), "green");
      add(openChest !== -1 && !item.favorite, "Put in chest", () => change("chest_store", { slot, type, chest: openChest }, done), "green");
      add(use && can("use"), use, act("use"), "green");
      add(item.equip && state.equipControl, "Equip", () => change("inventory_equip", { slot, type }, done), "green");
    } else if (box === "chest") add(true, "Take", () => change("chest_take", { slot, type, chest: openChest }, done), "green");
    else if (box === "shop") add(true, "Buy", () => change("shop_buy", { slot, type }), "green");
    else if (box !== "inventory") {
      add(state.equipControl, "Take off", () => change("equipment_unequip", { container: box, slot, type }, done), "green");
      add(box === "armor" && slot > 2 && slot < 10 && hidden.length, hidden[slot] ? "Show on character" : "Hide on character", () => change("equipment_extra", { action: "visibility", slot }));
    }
    add(state.craftControl, "Recipes", () => { sheet = null; lookUp(type, item.name); });
    if (box === "inventory" && slot !== TRASH) {
      add(can("favorite"), item.favorite ? "Unfavourite" : "Favourite", act("favorite"));
      add(can("split") && item.stack > 1, "Split half", act("split"));
      add(can("drop") && !item.favorite, "Drop", act("drop"));
      add(state.trashControl && !item.favorite, sheet.sure > performance.now() ? "Really trash?" : "Trash", () => {
        if (sheet.sure > performance.now()) { dropOn(box, slot, "inventory", TRASH); done(); return; }
        const mine = sheet;
        mine.sure = performance.now() + 2000;
        setTimeout(schedule, 2050);
        schedule();
      }, "red");
    }
    return all;
  }
  const price = (item) => (item.currency !== -1 && plain(item.priceText)) || coins(item.price);
  function drawSheet() {
    $("cover").hidden = !sheet;
    if (!sheet) { drawn.delete($("window")); return; }
    const close = button("X", () => openSheet(null), "red");
    if (sheet.what === "item") {
      const item = itemAt(sheet.box, sheet.slot);
      if (!item || item.type !== sheet.type) { sheet = null; return drawSheet(); }
      const data = [sheet.box, sheet.slot, item, sheet.details, sheet.sure > performance.now(), has("item", item.type), !!state.shop, state.shop && state.shop.money, openChest, hidden, state.itemActions];
      return draw($("window"), data, () => {
        const text = el("div", "", el("h2", "", item.name + (item.stack > 1 ? " (" + item.stack + ")" : ""))), value = sheet.details && sheet.details.stats && sheet.details.stats.value;
        text.style.setProperty("--rare", rare(item));
        if (sheet.box === "shop") text.append(el("div", "gold", "Price: " + price(item)), el("div", "muted", state.shop.money >= 0 ? "You have " + coins(state.shop.money) : ""));
        // The game's own rule: a fifth of the value, for the whole stack.
        else if (value >= 5) text.append(el("div", "gold", "Sells for " + coins(Math.floor(value / 5) * item.stack)));
        const body = el("div", "body scroll", ...(sheet.id ? about(sheet.details) : []));
        return [el("div", "head", el("div", "slot", icon("item", item.type)), text, close), body, el("div", "acts", ...itemButtons(item))];
      });
    }
    if (sheet.what === "buff") {
      const buff = list(state.buffDetails).find((b) => b.index === sheet.index && b.type === sheet.type);
      if (!buff) { sheet = null; return drawSheet(); }
      return draw($("window"), [buff.name, lasts(buff.time), buff.removable], () => [
        el("div", "head", el("div", "slot", icon("buff", buff.type)), el("div", "", el("h2", "", buff.name), el("div", "muted", buff.time > 0 && buff.time < 86400 ? lasts(buff.time) + " left" : "")), close),
        el("div", "acts", buff.removable ? button("End this effect", () => change("equipment_extra", { action: "buff", index: buff.index, type: buff.type }, () => openSheet(null)), "red") : null)]);
    }
    if (sheet.what === "info") return draw($("window"), [state.info, list(state.info).map((i) => has("info", i.icon))], () => [
      el("div", "head", el("div", "", el("h2", "", "Readings")), close),
      el("div", "body scroll", ...list(state.info).map((i) => el("div", "need", icon("info", i.icon) || el("i"), el("div", "muted", i.name), el("div", "", i.text))))]);
    drawBeast(close);
  }
  $("cover").addEventListener("click", (event) => { if (event.target === $("cover")) openSheet(null); });

  /* Held finger: a short description until it lifts */
  function openTip(box, slot, x, y) {
    const item = itemAt(box, slot);
    if (!item) return;
    tip = { item, details: null, id: inspect(box, slot, item), x, y };
    buzz(15);
    drawTip();
  }
  function closeTip() { tip = null; $("tip").hidden = true; }
  function drawTip() {
    if (!tip) return;
    const node = $("tip");
    node.replaceChildren(el("h2", "", tip.item.name + (tip.item.stack > 1 ? " (" + tip.item.stack + ")" : "")), ...(tip.id ? about(tip.details) : []));
    node.style.setProperty("--rare", rare(tip.item));
    node.hidden = false;
    const gap = innerHeight * 0.08, left = Math.max(8, Math.min(innerWidth - node.offsetWidth - 8, tip.x - node.offsetWidth / 2));
    node.style.left = left + "px";
    node.style.top = Math.max(8, tip.y - gap - node.offsetHeight > 0 ? tip.y - gap - node.offsetHeight : Math.min(innerHeight - node.offsetHeight - 8, tip.y + gap)) + "px";
  }

  /* On-screen keyboard: the panel never takes the focus from the game, so the system's keyboard stays away */
  const LAYOUT = { abc: ["1234567890", "qwertyuiop\u00e5", "asdfghjkl\u00f6\u00e4", "zxcvbnm,.-"], sym: ["1234567890", "!?@#%&*()=", "/+_:;\"'<>", ",.-\u00e9\u00e8\u00f1\u00fc\u00f8\u00e6"] };
  function type(value, change, done, max) { keys = { value, change, done, max: max || 30, shift: false, page: "abc" }; sound("open"); drawKeys(); schedule(); }
  function closeKeys() { keys = null; drawKeys(); schedule(); }
  function drawKeys() {
    $("keys").hidden = !keys;
    if (!keys) return;
    const set = (value) => { keys.value = value.slice(0, keys.max); keys.change(keys.value); buzz(8); drawKeys(); schedule(); };
    const key = (text, press, cls) => { const node = el("button", cls || "", text); node.addEventListener("pointerdown", (event) => { event.preventDefault(); press(); }); return node; };
    const field = el("div", "field", el("span", keys.value.length < 30 ? "short" : "", keys.value + "|"));
    const rows = LAYOUT[keys.page].map((row, i) => {
      const node = el("div", "keyrow");
      if (i === 3) node.append(key("Shift", () => { keys.shift = !keys.shift; drawKeys(); }, "big" + (keys.shift ? " on" : " quiet")));
      for (const ch of row) { const c = keys.shift ? ch.toUpperCase() : ch; node.append(key(c, () => { keys.shift = false; set(keys.value + c); })); }
      if (i === 3) node.append(key("Erase", () => set(keys.value.slice(0, -1)), "big quiet"));
      return node;
    });
    const last = el("div", "keyrow", key(keys.page === "abc" ? "?!/" : "abc", () => { keys.page = keys.page === "abc" ? "sym" : "abc"; drawKeys(); }, "big quiet"),
      key("Space", () => set(keys.value + " "), "space"), key("Clear", () => set(""), "big quiet"), key(keys.done ? "Send" : "Done", () => { if (keys.done) keys.done(); else closeKeys(); }, "big green"));
    if (keys.done) last.append(key("Hide", closeKeys, "big quiet"));
    $("keys").replaceChildren(...(keys.done ? [] : [field]), ...rows, last);
  }
  const searchButton = (value, set) => button(value ? "\"" + value + "\"" : "Search", () => type(value, set), value ? "on" : "quiet");

  /* Crafting */
  const askRecipes = () => { recipeId = ask("craft_list", {}); };
  function pickRecipe(row) {
    recipe = row ? { row, info: null, id: 0 } : null;
    if (row) recipe.id = ask("recipe_details", { recipe: row.recipe, type: row.type });
    schedule();
  }
  const craft = (amount) => change("craft", { recipe: recipe.row.recipe, type: recipe.row.type, amount });
  /** Everything that makes an item, or is made from it. */
  function lookUp(type_, name) {
    guide = { type: type_, name, makes: null, uses: null };
    guideId = ask("recipe_lookup", { type: type_ });
    craftPart = "guide";
    $("guide").scrollTop = 0;
    if (tab === "craft") schedule(); else show("craft");
  }
  function recipeLine(r) {
    const node = el("div", "line panel", icon("item", r.type) || el("div"), el("div", "", el("div", "", r.name + (r.stack > 1 ? " (" + r.stack + ")" : "")), el("div", "sub", r.ingredients), el("div", "sub", r.requires)));
    node.addEventListener("click", () => { if (!guide || r.type !== guide.type) { sound("tick"); lookUp(r.type, r.name); } });
    return node;
  }
  function itemCell(item, press) {
    const node = el("div", "slot", icon("item", item.type) || el("div", "name", item.name), item.stack > 1 ? el("div", "count", String(item.stack)) : null);
    node.addEventListener("click", () => { sound("tick"); press(); });
    return node;
  }
  function drawCraft() {
    const count = list(banners).reduce((sum, b) => sum + b.count, 0);
    chips($("craftparts"), [["recipes", "Recipes", 36], state.bannerControl && ["banners", "Banners" + (count ? " (" + count + ")" : ""), 1615], ["guide", "Guide", 267]].filter(Boolean), craftPart, (part) => {
      craftPart = part;
      if (part === "guide") guide = null;
      if (part === "banners") bannersId = ask("banner_list", {});
    });
    $("craftbody").hidden = craftPart !== "recipes"; $("banners").hidden = craftPart !== "banners"; $("guide").hidden = craftPart !== "guide";
    if (craftPart === "recipes") {
      const rows = list(recipes).filter((r) => !recipeSearch || r.name.toLowerCase().includes(recipeSearch.toLowerCase()));
      draw($("recipes"), [rows.map((r) => [r, has("item", r.type)]), !recipes, recipe && recipe.row.recipe, recipeSearch], () => {
        const top = el("div", "tools", el("div", "label", "Can make now"), searchButton(recipeSearch, (value) => { recipeSearch = value; }));
        if (!rows.length) return [top, el("div", "empty muted", recipes ? "Nothing here.\nStand near a workbench or furnace for more." : "Looking for recipes")];
        const grid = el("div", "cells");
        grid.append(...rows.map((r) => {
          const node = itemCell(r, () => pickRecipe(r));
          if (recipe && recipe.row.recipe === r.recipe) node.classList.add("picked");
          return node;
        }));
        return [top, grid];
      });
      const info = recipe && recipe.info, needs = list(info && info.ingredients);
      draw($("recipe"), [recipe, recipe && has("item", recipe.row.type), needs.map((i) => has("item", i.type))], () => {
        if (!recipe) return [el("div", "empty", "Tap an item to see what it does and what it needs.")];
        const { row } = recipe, title = el("div", "", el("h2", "", row.name), row.stack > 1 ? el("div", "muted", "Makes " + row.stack) : null);
        title.style.setProperty("--rare", rare(row));
        const body = el("div", "body scroll", ...about(info));
        if (info && !info.changed) {
          body.append(el("h3", "", "Needs"), ...needs.map((i) => el("div", "need", icon("item", i.type) || el("i"), el("div", "", i.name),
            el("div", i.have < 0 ? "" : i.have >= i.stack ? "good" : "bad", (i.have < 0 ? "" : i.have + " / ") + i.stack))));
          if (info.requires) body.append(el("div", "muted", info.requires));
        }
        // Holding the button keeps crafting, one after the other.
        const one = el("button", "green", "Craft");
        one.addEventListener("pointerdown", () => { crafting = true; craftedAt = performance.now() + 350; craft(1); });
        const acts = el("div", "row", one, row.times > 1 ? button("All (" + row.times + ")", () => craft(row.times), "green") : null, button("Recipes", () => lookUp(row.type, row.name)));
        return [el("div", "head", el("div", "slot", icon("item", row.type), row.stack > 1 ? el("div", "count", String(row.stack)) : null), title), body, acts];
      });
    } else if (craftPart === "banners") {
      draw($("banners"), [banners, list(banners).map((b) => has("item", b.type))], () => {
        if (!list(banners).length) return [el("div", "empty", banners ? "No banners to claim.\nEvery 50 kills of a creature earns one." : "Looking for banners")];
        return banners.map((b) => el("div", "line panel", icon("item", b.type) || el("div"), el("div", "", b.name, el("div", "sub", b.count + " to claim")),
          el("div", "acts", button("Claim 1", () => change("banner_claim", { banner: b.banner, amount: 1 })), b.count > 1 ? button("Claim all", () => change("banner_claim", { banner: b.banner, amount: b.count }), "green") : null)));
      });
    } else if (guide) {
      const rows = list(guide.makes).concat(list(guide.uses));
      draw($("guide"), ["item", guide, rows.map((r) => has("item", r.type))], () => {
        const top = el("div", "tools", el("div", "label", "Recipes with ", el("b", "", guide.name)), button("Other item", () => { guide = null; schedule(); }, "quiet"));
        if (!guide.makes) return [top];
        return [top, el("div", "title", guide.makes.length ? "How to make it" : "It cannot be crafted"), ...guide.makes.map(recipeLine),
          ...(guide.uses.length ? [el("div", "title", "What it is used for"), ...guide.uses.map(recipeLine)] : [])];
      });
    } else {
      const own = new Map([...(boxes.inventory || new Map()).values()].map((i) => [i.type, { type: i.type, name: i.name }]));
      const items = guideSearch ? list(found) : [...own.values()];
      draw($("guide"), ["pick", items, items.map((i) => has("item", i.type)), guideSearch], () => {
        const grid = el("div", "cells wide");
        grid.append(...items.map((i) => itemCell(i, () => lookUp(i.type, i.name))));
        return [el("div", "tools", el("div", "label", guideSearch ? "Items found" : "Your items: tap one to see its recipes"), searchButton(guideSearch, (value) => {
          guideSearch = value; found = null;
          if (value.trim()) foundId = ask("item_search", { text: value.trim() });
        })), items.length ? grid : el("div", "empty", guideSearch ? "Nothing found" : "")];
      });
    }
  }

  /* Equipment */
  function drawGear() {
    draw($("gearhead"), [state.defense, extras.loadout, extras.loadouts], () => [el("div", "label", "Defense: ", el("b", "", String(state.defense))), extras.loadouts > 1 ? el("div", "muted", "Armor set") : null,
      ...(extras.loadouts > 1 ? range(0, extras.loadouts).map((i) => button(String(i + 1), () => change("equipment_extra", { action: "loadout", index: i }), extras.loadout === i ? "on" : "")) : [])].filter(Boolean));
    drawGrid($("gear"), cells("armor", range(0, 20)).concat(cells("dye", range(0, 10))));
    draw($("petshead"), [extras.pet, extras.light], () => {
      const all = [el("div", "label", "Pets, mounts and hook")];
      for (const [key, text] of [["pet", "Pet"], ["light", "Light"]])
        if (extras[key] && extras[key] !== "none") all.push(button(text + (extras[key] === "hidden" ? ": off" : ": on"), () => change("equipment_extra", { action: key }), extras[key] === "hidden" ? "red" : "green"));
      return all;
    });
    drawGrid($("pets"), cells("miscEquips", range(0, 5)).concat(cells("miscDyes", range(0, 5))));
  }
  function drawChest() {
    draw($("chestbuttons"), [openChest, can("chest_sort")], () => [["Loot all", "loot"], ["Deposit all", "deposit"], ["Quick stack", "stack"], ["Restock", "restock"]]
      .map(([text, action]) => button(text, () => change("chest_action", { action, chest: openChest })))
      .concat(can("chest_sort") ? [button("Sort", () => change("item_action", { action: "chest_sort", chest: openChest }))] : []));
    drawGrid($("chest"), cells("chest", range(0, chestSize)));
    drawGrid($("chestbag"), cells("inventory", range(10, COINS)));
  }

  /* People: the town and the bestiary */
  function person(npc, sub, ...acts) {
    return el("div", "line panel", icon("town", npc.head) || el("div"), el("div", "", npc.name + (npc.role && npc.role !== npc.name ? " the " + npc.role : ""), sub), el("div", "acts", ...acts));
  }
  const askPeople = () => { peopleId = ask("people_list", {}); };
  function askBeasts(page) { beastsId = ask("bestiary_list", { page }); }
  function drawPeople() {
    const parts = [["town", "Town", 267], state.bestiaryControl && ["beasts", "Bestiary", 531]].filter(Boolean);
    chips($("peopleparts"), parts, peoplePart, (part) => { peoplePart = part; if (part === "beasts" && !beasts) { beasts = { rows: [], known: 0, total: 0, more: true }; askBeasts(0); } });
    const town = peoplePart === "town";
    $("town").hidden = !town; $("beastfilter").hidden = $("beasts").hidden = town;
    if (town) return draw($("town"), [people, room, list(people).map((n) => has("town", n.head))], () => {
      const housing = (action, npc) => () => { roomId = ask("housing", npc ? { action, npc: npc.npc, type: npc.type } : { action }); buzz(15); };
      const rows = [el("div", "tools", el("div", "label", "Stand in a room to check it or move someone in"), button("Check room", housing("check"), "green"))];
      if (room) rows.push(el("div", room.ok ? "title good" : "title bad", list(room.lines).map(plain).filter(Boolean).join(" ") || (room.ok ? "Done" : room.reason === "rules" ? "They never take a house" : "That did not work")));
      if (people && !people.length) rows.push(el("div", "empty", "Nobody lives here yet."));
      return rows.concat(list(people).map((n) => person(n, el("div", "sub " + (n.homeless ? "bad" : "good"), n.wanders ? "Travels" : n.homeless ? "No home" : "Has a home"),
        n.wanders ? null : button("Move in", housing("move", n), "green"), n.wanders || n.homeless || n.pet ? null : button("Move out", housing("evict", n), "red"))));
    });
    const all = beasts ? beasts.rows : [], places = [...new Set(all.flatMap((b) => b.places))].sort();
    draw($("beastfilter"), [beastKind, habitat, beastSearch, beasts && beasts.known, beasts && beasts.total, places.length], () => [["all", "All"], ["enemy", "Enemies"], ["boss", "Bosses"], ["critter", "Critters"], ["town", "Town"], ["found", "Found"]]
      .map(([id, text]) => button(id === "found" && beasts ? "Found " + beasts.known + "/" + beasts.total : text, () => { beastKind = id; $("beasts").scrollTop = 0; schedule(); }, id === beastKind ? "on" : "quiet"))
      .concat(button(habitat || "Anywhere", () => { habitat = places[places.indexOf(habitat) + 1] || ""; $("beasts").scrollTop = 0; schedule(); }, habitat ? "on" : "quiet"), searchButton(beastSearch, (value) => { beastSearch = value; })));
    const rows = all.filter((b) => (beastKind === "all" || (beastKind === "found" ? b.unlock > 0 : b.kind === beastKind)) && (!habitat || b.places.includes(habitat)) &&
      (!beastSearch || b.name.toLowerCase().includes(beastSearch.toLowerCase())));
    draw($("beasts"), [rows.map((b) => [b.id, b.unlock, b.kills]), !beasts], () => {
      if (!rows.length) return [el("div", "empty", beasts && !beasts.more ? "Nothing matches." : "Opening the bestiary")];
      const grid = el("div", "beasts");
      grid.append(...rows.map((b) => {
        const node = el("div", "beast" + (b.unlock ? "" : " unknown")), img = el("img"), key = "npc" + b.type;
        img.dataset.icon = key;
        if (icons.has(key)) img.src = icons.get(key).src; else beastWatch.observe(node);
        node.dataset.type = b.type;
        const [one, two] = land(b.places[0]);
        node.style.setProperty("--h1", one); node.style.setProperty("--h2", two);
        node.append(img, el("div", "name", b.name || "?"));
        if (b.kills) node.append(el("div", "kills", String(b.kills)));
        node.addEventListener("click", () => { openSheet({ what: "beast", beast: b, details: null, id: ask("bestiary_entry", { netId: b.id }) }); });
        return node;
      }));
      return [grid];
    });
  }
  // Hundreds of creatures: a picture is fetched only when its card comes into view.
  const beastWatch = new IntersectionObserver((entries) => {
    for (const entry of entries) if (entry.isIntersecting) { want("npc", Number(entry.target.dataset.type)); if (icons.has("npc" + entry.target.dataset.type)) beastWatch.unobserve(entry.target); }
  }, { root: $("beasts"), rootMargin: "200px" });
  function land(name) {
    const n = (name || "").toLowerCase(), is = (...words) => words.some((w) => n.includes(w));
    return is("snow", "ice", "frost") ? ["#8fb8dc", "#4a6c96"] : is("jungle") ? ["#4f9a4a", "#1f4a2a"] : is("corrupt") ? ["#6a4a90", "#2c1c48"] : is("crimson") ? ["#96404a", "#401418"]
      : is("hallow") ? ["#b490d8", "#5a78a8"] : is("desert", "sand") ? ["#cda860", "#7a5a2c"] : is("ocean") ? ["#4a90d0", "#1c4478"] : is("underworld") ? ["#a04020", "#3a0c04"]
      : is("dungeon") ? ["#4a5a90", "#1a2244"] : is("mushroom") ? ["#3a5ab0", "#141c50"] : is("cavern", "underground") ? ["#6a5a48", "#2c241c"] : is("sky", "space") ? ["#5a80d0", "#18224c"]
      : is("night") ? ["#2c3c70", "#10183a"] : n ? ["#6aa8d8", "#3c7a48"] : ["#33496e", "#1d2b46"];
  }
  function drawBeast(close) {
    const { beast, details: d } = sheet, key = "npc" + beast.type, drops = list(d && d.drops);
    want("npc", beast.type);
    draw($("window"), [beast, d, icons.has(key), drops.map((i) => has("item", i.type))], () => {
      const img = icon("npc", beast.type, "portrait"), title = el("div", "", el("h2", "", beast.name || "Unknown creature"), el("div", "muted", beast.unlock ? "Defeated " + beast.kills + (d && d.rare ? ", rare" : "") : ""));
      if (img && !beast.unlock) img.style.filter = "brightness(0)";
      const body = el("div", "body scroll"), row = (name, value) => body.append(el("div", "need", el("i"), el("div", "muted", name), el("div", "", String(value))));
      if (!beast.unlock) body.append(el("div", "muted", "Find it to learn about it."));
      else if (d) {
        if (d.flavor) body.append(el("div", "", plain(d.flavor)));
        if (list(d.habitats).length) body.append(el("h3", "", "Found in"), el("div", "", d.habitats.join(", ")));
        if (d.stats) { body.append(el("h3", "", "Stats")); row("Life", d.stats.life); row("Damage", d.stats.damage); row("Defense", d.stats.defense);
          row("Knockback resistance", Math.round((1 - d.stats.knockback) * 100) + "%"); if (d.stats.coins > 0) row("Drops", coins(d.stats.coins)); }
        if (drops.length) body.append(el("h3", "", "Items"), ...drops.map((i) => el("div", "need", icon("item", i.type) || el("i"), el("div", "", i.name + (i.max > 1 ? " (" + (i.min === i.max ? i.min : i.min + " to " + i.max) + ")" : "")),
          el("div", "muted", i.rate >= 0 ? (i.rate * 100 >= 10 ? Math.round(i.rate * 100) : +(i.rate * 100).toFixed(2)) + "%" : i.caught ? "caught" : ""))));
        if (beast.unlock < 4 && beast.kind !== "town" && beast.kind !== "critter") body.append(el("h3", "", "Defeat more of them to learn the rest."));
      }
      return [el("div", "head", img || "", title, close), body];
    });
  }

  /* Conversations and shops */
  function drawTalk() {
    const talk = state.talk, nearby = list(state.nearby), present = talk ? [talk] : nearby;
    draw($("talk"), [talk, !!state.shop, nearby, present.map((n) => has("town", n.head))], () => {
      if (!talk) return nearby.length ? nearby.map((npc) => person(npc, null, button("Talk", () => change("talk", { action: "start", npc: npc.npc, type: npc.type }), "green"))) : [el("div", "empty", "Nobody is close enough to talk to.")];
      const rows = [person(talk, null, button("Goodbye", () => change("talk", { action: "close" }), "red"))], choices = el("div", "choices");
      // The wares need the room.
      if (plain(talk.text) && !state.shop) rows.push(el("p", "panel", plain(talk.text)));
      choices.append(...list(talk.buttons).filter((b) => plain(b.text) && b.kind !== "CloseChat").map((b) =>
        button(plain(b.text) + (b.coins > 0 ? " (" + coins(b.coins) + ")" : ""), () => {
          // The Guide's crafting help is the recipe lookup here.
          if (b.kind === "GuideReverseCrafting") { guide = null; craftPart = "guide"; show("craft"); } else change("talk", { action: "button", button: b.id, text: b.text });
        }, b.kind === "OpenShop" ? "green" : "")));
      if (state.shop) rows.push(el("div", "title", (state.shop.money >= 0 ? "You have " + coins(state.shop.money) + ". " : "") + "To sell, tap one of your items."));
      return [rows[0], choices, ...rows.slice(1)];
    });
    $("shop").hidden = !state.shop;
    if (state.shop) drawGrid($("shop"), cells("shop", range(0, Math.max(30, ...list(state.shop.items).map((i) => i.slot + 1)))));
  }

  /* Chat and emotes */
  const BUBBLE = 1000; // the empty bubble of the emote sheet
  function openChat(part) {
    chat = part;
    sound(part ? "open" : "close");
    if (part === "chat") { chatId = ask("chat_log", {}); type(chatText, (value) => { chatText = value; }, sendChat, 200); } else if (keys) closeKeys();
    if (part === "emotes" && !emotes) emotesId = ask("emote_list", {});
    schedule();
  }
  function sendChat() {
    if (!chatText.trim()) return;
    change("chat_send", { text: chatText }, () => { chatText = ""; if (keys) { keys.value = ""; drawKeys(); } chatId = ask("chat_log", {}); });
  }
  function drawChat() {
    $("chat").hidden = !chat;
    if (!chat) return;
    $("chat").style.bottom = chat === "chat" && keys ? $("keys").offsetHeight + innerHeight * 0.02 + "px" : "";
    draw($("chat"), [chat, chat === "chat" ? [chatLines, chatText, !!keys] : [emotes, has("emote", BUBBLE), list(emotes).map((g) => g.emotes.map((e) => has("emote", e.id)))]], () => {
      const top = el("div", "row", button("Chat", () => openChat("chat"), chat === "chat" ? "on" : "quiet"), state.emoteControl ? button("Emotes", () => openChat("emotes"), chat === "emotes" ? "on" : "quiet") : null, button("Close", () => openChat(null), "red"));
      if (chat === "chat") {
        const log = el("div", "log scroll", ...chatLines.slice().reverse().map((runs) => el("p", "", ...runs.map((r) => { const span = el("span", "", r.text); span.style.color = r.color; return span; }))));
        const field = el("div", "field", el("span", chatText.length < 45 ? "short" : "", chatText + (keys ? "|" : "") || "Tap to write"));
        field.addEventListener("click", () => { if (!keys) type(chatText, (value) => { chatText = value; }, sendChat, 200); });
        return [top, log, field];
      }
      return [top, el("div", "emotes scroll", ...list(emotes).flatMap((g) => {
        const grid = el("div", "cells");
        grid.append(...g.emotes.map((e) => { const node = el("div", "emote", icon("emote", BUBBLE), icon("emote", e.id) || e.name); node.addEventListener("click", () => { change("emote", { emote: e.id }); openChat(null); }); return node; }));
        return [el("div", "title", g.name), grid];
      }))];
    });
  }

  /* Map */
  const map = window.createMap($("map"), {
    send, icon: (group, id) => { want(group, id); return icons.get(group + id); }, info: (text) => { $("mapinfo").textContent = text; },
    nextId: () => ++lastId, haptic: () => buzz(15), changed: () => drawMapButtons(),
  });
  function drawMapButtons() {
    draw($("mapbuttons"), [map.marked], () => [button("-", () => map.zoom(false)), button("+", () => map.zoom(true)), button("To player", () => map.follow()),
      button("World", () => map.overview()), button(map.marked ? "Remove mark" : "Mark here", () => { map.mark(); drawMapButtons(); }, map.marked ? "red" : "green")]);
  }

  /* Tabs */
  function visibleTabs() {
    return Object.keys(TABS).filter((name) => name === "craft" ? state.craftControl : name === "chest" ? openChest !== -1
      : name === "talk" ? !!state.talk || list(state.nearby).length > 0 : name === "gear" ? state.equipControl : name === "people" ? state.townControl : true);
  }
  function show(name) {
    if (name !== tab) {
      if (tab === "map") map.show(false);
      tab = name;
      if (keys && !chat) closeKeys();
      if (name !== "chest" && name !== "talk") keep.set("tab", name);
    }
    if (chat) openChat(null);
    sheet = null; closeTip();
    render();
    if (name === "map") map.show(true);
    refresh();
  }
  // What can be crafted and who is where changes as the player walks and gathers.
  function refresh() {
    if (!state) return;
    if (chat === "chat") chatId = ask("chat_log", {});
    if (tab === "people" && peoplePart === "town") askPeople();
    if (tab === "craft" && craftPart === "banners") bannersId = ask("banner_list", {});
    if (tab === "craft" && craftPart === "recipes" && !waiting) {
      askRecipes();
      if (recipe) recipe.id = ask("recipe_details", { recipe: recipe.row.recipe, type: recipe.row.type });
    }
  }
  function followGame() {
    const chest = state.chestControl ? state.chestId : -1, npc = state.talk ? state.talk.npc : -1;
    const opened = chest !== openChest && chest !== -1 ? "chest" : npc !== talker && npc !== -1 ? "talk" : "";
    openChest = chest; talker = npc;
    if (opened && tab !== opened) { if (tab !== "chest" && tab !== "talk") tabBefore = tab; show(opened); }
    else if (!visibleTabs().includes(tab)) show(visibleTabs().includes(tabBefore) ? tabBefore : "items");
  }

  const PLACE = { forest: "Forest", underworld: "Underworld", dungeon: "Dungeon", mushroom: "Mushroom", corruption: "Corruption", crimson: "Crimson", hallow: "Hallow", jungle: "Jungle", snow: "Snow",
    desert: "Desert", ocean: "Ocean", space: "Sky", caverns: "Caverns", underground: "Underground" };
  let lastHealth = null, lastMana = null;
  function pulse(color) {
    const node = $("pulse");
    node.style.boxShadow = "inset 0 0 " + innerHeight * 0.12 + "px " + color;
    node.classList.remove("go");
    void node.offsetWidth;
    node.classList.add("go");
  }
  function drawTop() {
    if (lastHealth !== null && !state.dead) {
      if (state.health < lastHealth) pulse("#f22"); else if (state.health > lastHealth + 9) pulse("#3f5"); else if (state.mana > lastMana + 19) pulse("#47f");
    }
    lastHealth = state.health; lastMana = state.mana;
    const pictures = hearts && has("ui", UI.heart) && has("ui", UI.goldheart) && has("ui", UI.star);
    if (!pictures) {
      if (drawn.get($("vitals")) !== "bars") {
        drawn.set($("vitals"), "bars");
        const make = (cls) => el("div", "bar " + cls, el("div", "fill"), el("span"));
        $("vitals").replaceChildren(make("life"), make("mana"));
      }
      const set = (node, value, max, text) => { node.firstChild.style.transform = "scaleX(" + (max > 0 ? Math.max(0, Math.min(1, value / max)) : 0) + ")"; node.lastChild.textContent = text; };
      set($("vitals").firstChild, state.health, state.maxHealth, state.dead ? "You died" : "Life " + state.health + " / " + state.maxHealth);
      set($("vitals").lastChild, state.mana, state.maxMana, "Mana " + state.mana + " / " + state.maxMana);
    } else draw($("vitals"), [state.health, state.maxHealth, state.mana, state.maxMana], () => {
      const row = (value, max, each, limit, picture) => {
        const count = Math.max(1, Math.min(limit, Math.floor(max / each))), share = max / count;
        return el("div", "hearts", ...range(0, count).map((i) => { const img = icon("ui", picture(i)); img.style.opacity = Math.max(0.15, Math.min(1, (value - i * share) / share)); return img; }));
      };
      const golden = Math.max(0, Math.floor((state.maxHealth - 400) / 5));
      return [row(state.health, state.maxHealth, 20, 20, (i) => (i < golden ? UI.goldheart : UI.heart)), row(state.mana, state.maxMana, 20, 20, () => UI.star)];
    });
    const env = state.env || {};
    $("place").textContent = (env.day ? "Day" : "Night") + (PLACE[env.zone] ? ", " + PLACE[env.zone] : "");
    draw($("topbuttons"), [state.paused, state.hudHidden, state.hudControl, state.chatControl, state.pauseControl], () => [
      state.pauseControl ? button(state.paused ? "Resume" : "Pause", () => send("pause", { on: !state.paused }), state.paused ? "on" : "") : null,
      state.chatControl ? button("Chat", () => openChat("chat")) : null,
      state.hudControl ? button(state.hudHidden ? "Show HUD" : "Hide HUD", () => { wantHud = state.hudHidden ? "show" : "hide"; keep.set("hud", wantHud); send("hud", { on: wantHud === "hide" }); }) : null].filter(Boolean));
  }
  $("vitals").addEventListener("click", () => { hearts = !hearts; keep.set("hearts", hearts ? "1" : ""); drawn.delete($("vitals")); sound("tick"); schedule(); });
  function drawBottom() {
    const buffs = list(state.buffDetails);
    draw($("buffs"), buffs.map((b) => [b.type, b.index, b.time > 0 && b.time < 86400 ? lasts(b.time) : "", has("buff", b.type)]), () => buffs.map((b) => {
      const node = el("div", "buff", icon("buff", b.type) || b.name, b.time > 0 && b.time < 86400 ? el("span", "", lasts(b.time)) : null);
      node.addEventListener("click", () => openSheet({ what: "buff", index: b.index, type: b.type }));
      return node;
    }));
    const held = itemAt("inventory", state.selected), info = list(state.info);
    $("held").textContent = held ? held.name : "";
    $("held").style.color = held ? rare(held) : "";
    draw($("info"), [info, info.slice(0, 2).map((i) => has("info", i.icon))], () => {
      const all = info.slice(0, 2).map((i) => el("div", "", icon("info", i.icon) || el("i"), " " + i.text));
      if (info.length > 2) all.push(button("+" + (info.length - 2), () => openSheet({ what: "info" }), "quiet"));
      return all;
    });
    drawGrid($("hotbar"), cells("inventory", range(0, 10)));
  }

  function render() {
    $("wait").textContent = link === "port_busy" ? "Another app is using this companion's port."
      : idle ? (idle.multiplayer ? "The companion works in single-player worlds." : "Enter a world to see your inventory.")
      : state ? "" : "Waiting for Terraria";
    if (!state) return;
    drawTop();
    const tabs = visibleTabs();
    draw($("tabs"), [tabs, tab, tabs.map((name) => has("item", TABS[name][1]))], () => tabs.map((name) => {
      const node = button(TABS[name][0], () => { buzz(15); show(name); }, name === tab ? "on" : "quiet", TABS[name][1]);
      node.dataset.name = name;
      return node;
    }));
    for (const section of document.querySelectorAll("section")) section.classList.toggle("on", section.dataset.tab === tab);
    if (tab === "items") {
      chips($("chips"), KINDS.map(([text, pic], i) => [i, text, pic]), kind, (id) => { kind = id; });
      drawGrid($("bag"), cells("inventory", range(10, COINS)));
      draw($("bagtools"), [can("stack_nearby"), can("sort"), search], () => [el("div", "label", "Coins and ammo"), searchButton(search, (value) => { search = value; }),
        can("stack_nearby") ? button("Stack to chests", () => change("item_action", { action: "stack_nearby" })) : null, can("sort") ? button("Sort", () => change("item_action", { action: "sort" })) : null].filter(Boolean));
      drawGrid($("side"), cells("inventory", range(COINS, 58)).concat(state.trashControl ? [["inventory", TRASH]] : []));
      if ($("side").lastChild && state.trashControl) $("side").lastChild.style.gridColumn = 10;
    } else if (tab === "gear") drawGear();
    else if (tab === "map") drawMapButtons();
    else if (tab === "craft") drawCraft();
    else if (tab === "chest") drawChest();
    else if (tab === "people") drawPeople();
    else drawTalk();
    drawBottom();
    drawSheet();
    drawChat();
    if (drag && drag.moving) markDrag();
  }
  let queued = false;
  function schedule() {
    if (queued) return;
    queued = true;
    requestAnimationFrame(() => { queued = false; render(); });
  }

  /* Touch: tap, double-tap, hold and drag on the slots. Grids are rebuilt while the game runs, so only slot numbers are kept. */
  function dropOn(box, from, toBox, to) {
    const item = itemAt(box, from), target = itemAt(toBox, to), type_ = item && item.type;
    if (!item || (box === toBox && from === to)) return;
    if (box === "inventory") {
      if (toBox === "inventory" && to === TRASH) change("inventory_trash", { slot: from, type: type_, trashType: target ? target.type : 0 });
      else if (toBox === "inventory") change("inventory_move", { from, to, fromType: type_, toType: target ? target.type : 0 });
      else if (toBox === "chest") change("chest_store", { slot: from, type: type_, chest: openChest });
      else if (toBox === "shop") change("shop_sell", { slot: from, type: type_ });
      else change("inventory_equip", { slot: from, type: type_ });
    } else if (toBox === "inventory") {
      if (box === "chest") change("chest_take", { slot: from, type: type_, chest: openChest });
      else if (box === "shop") change("shop_buy", { slot: from, type: type_ });
      else change("equipment_unequip", { container: box, slot: from, type: type_ });
    }
  }
  function dropAtEdge(edge, slot) {
    const item = itemAt("inventory", slot);
    if (!item) return;
    const act = (action) => change("item_action", { action, slot, type: item.type });
    if (edge === "right") item.favorite ? toast(FAILED.favorite) : dropOn("inventory", slot, "inventory", TRASH);
    else if (edge === "left") act("favorite");
    else if (edge === "top") item.favorite ? toast(FAILED.favorite) : act("drop");
    else if (item.equip) change("inventory_equip", { slot, type: item.type });
    else if (item.use) act("use");
    else toast("That cannot be used from here");
  }
  let lastTap = null;
  function tap(box, slot) {
    const item = itemAt(box, slot);
    sound("tick");
    if (tab === "chest" && slot >= 10 - 10 * (box === "chest")) {
      // Like the game's shift-click: straight to the other side.
      if (box === "chest") dropOn(box, slot, "inventory", 0); else dropOn(box, slot, "chest", 0);
      return;
    }
    if (box === "inventory" && slot < 10 && state.hotbarControl && slot !== state.selected) {
      send("hotbar_select", { slot, requestId: ++lastId });
      buzz(15);
      return;
    }
    if (!item) return;
    // A stack waits a moment for the second tap that splits it.
    if (lastTap && lastTap.box === box && lastTap.slot === slot) {
      clearTimeout(lastTap.timer);
      lastTap = null;
      change("item_action", { action: "split", slot, type: item.type });
    } else if (box === "inventory" && slot < COINS && item.stack > 1 && can("split")) {
      if (lastTap) clearTimeout(lastTap.timer);
      lastTap = { box, slot, timer: setTimeout(() => { lastTap = null; if (state) openItem(box, slot); }, 230) };
    } else openItem(box, slot);
  }
  let drag = null;
  const slotUnder = (x, y) => {
    const node = document.elementFromPoint(x, y), slot = node && node.closest("[data-box]");
    return slot ? { box: slot.dataset.box, slot: Number(slot.dataset.slot) } : null;
  };
  const same = (a, b) => !!a && !!b && a.box === b.box && a.slot === b.slot;
  function markDrag() {
    const moving = drag && drag.moving;
    for (const node of document.querySelectorAll("section.on [data-box], #hotbar [data-box]")) {
      const slot = { box: node.dataset.box, slot: Number(node.dataset.slot) };
      node.classList.toggle("dragged", !!moving && same(slot, drag.from));
      node.classList.toggle("over", !!moving && !drag.edge && same(slot, drag.over) && !same(slot, drag.from));
    }
    $("ghost").hidden = !moving;
    $("edges").hidden = !moving || drag.from.box !== "inventory";
    for (const node of $("edges").children) node.classList.toggle("on", !!moving && drag.edge === node.className.split(" ")[0]);
  }
  /** An edge (its coloured band) or another tab counts once the finger has rested there. */
  function rest(x, y) {
    const node = document.elementFromPoint(x, y), over = node && node.closest("nav button");
    const band = [...$("edges").children].find((n) => { const r = n.getBoundingClientRect(); return r.width && x >= r.left && x <= r.right && y >= r.top && y <= r.bottom; });
    const edge = band ? band.className.split(" ")[0] : "";
    const spot = edge || (over && over.dataset.name !== tab ? "tab:" + over.dataset.name : "");
    // Passing along a band, to a slot under it, is not resting.
    const still = Math.hypot(x - drag.restX, y - drag.restY) < Math.min(innerWidth, innerHeight) * 0.03;
    if (spot === drag.spot && (still || !edge)) return;
    drag.spot = spot; drag.edge = ""; drag.restX = x; drag.restY = y;
    clearTimeout(drag.timer);
    if (spot) drag.timer = setTimeout(() => {
      if (!drag) return;
      if (spot.startsWith("tab:")) { if (spot !== "tab:map") show(spot.slice(4)); } else drag.edge = spot;
      buzz(25);
      markDrag();
    }, EDGE_MS);
  }
  document.addEventListener("pointerdown", (event) => {
    if (drag || !state || sheet || chat || keys) return;
    const from = slotUnder(event.clientX, event.clientY);
    if (!from) return;
    drag = { from, id: event.pointerId, x: event.clientX, y: event.clientY, moving: false, over: from, spot: "", edge: "", eye: event.target.dataset && event.target.dataset.eye };
    // The shop and a large chest can scroll, so the browser keeps those touches.
    if (from.box !== "shop" && !(from.box === "chest" && chestSize > 40)) document.body.setPointerCapture(event.pointerId);
    drag.hold = setTimeout(() => { if (drag && !drag.moving) { drag.held = true; openTip(from.box, from.slot, event.clientX, event.clientY); } }, HOLD_MS);
  });
  document.addEventListener("pointermove", (event) => {
    if (!drag || event.pointerId !== drag.id) return;
    if (!drag.moving) {
      const far = Math.hypot(event.clientX - drag.x, event.clientY - drag.y) > Math.min(innerWidth, innerHeight) * 0.025;
      const item = itemAt(drag.from.box, drag.from.slot);
      if (!far || !item) return;
      clearTimeout(drag.hold);
      closeTip();
      if (drag.from.box === "shop") return;
      drag.moving = true; drag.held = false;
      $("ghost").replaceChildren(icon("item", item.type) || item.name);
      sound("grab");
      buzz(10);
    }
    drag.over = slotUnder(event.clientX, event.clientY);
    $("ghost").style.transform = "translate(" + event.clientX + "px," + event.clientY + "px)";
    rest(event.clientX, event.clientY);
    markDrag();
  });
  function drop(event, cancelled) {
    if (!drag || event.pointerId !== drag.id) return;
    const done = drag;
    drag = null;
    clearTimeout(done.hold); clearTimeout(done.timer);
    closeTip();
    markDrag();
    if (cancelled || !state || done.held) return;
    if (!done.moving) {
      if (!same(slotUnder(event.clientX, event.clientY), done.from)) return;
      if (done.eye) change("equipment_extra", { action: "visibility", slot: Number(done.eye) }); else tap(done.from.box, done.from.slot);
    } else if (done.edge) dropAtEdge(done.edge, done.from.slot);
    else if (done.over) dropOn(done.from.box, done.from.slot, done.over.box, done.over.slot);
  }
  document.addEventListener("pointerup", (event) => { crafting = false; drop(event, false); });
  document.addEventListener("pointercancel", (event) => { crafting = false; drop(event, true); });

  /* Messages */
  function result(m) {
    if (m.requestId !== waiting) return;
    waiting = 0;
    if (m.ok && waitingFor) waitingFor();
    if (m.action === "craft") {
      if (m.ok && m.onCursor) { crafting = false; toast("No room, so it is on the cursor"); }
      if (m.ok && crafting && recipe) setTimeout(() => { if (crafting && recipe && state) craft(1); }, Math.max(120, craftedAt - performance.now()));
      else refresh();
    }
    if (m.action === "banner") bannersId = ask("banner_list", {});
    if (m.ok) { if (m.action === "buy") toast("Bought"); else if (m.action === "sell") toast("Sold"); return; }
    crafting = false;
    toast(m.reason === "full" ? (m.action === "split" ? "No empty slot for the split stack" : "No room in the inventory")
      : m.reason === "rules" ? REFUSED[m.action] || "Terraria cannot do that now" : FAILED[m.reason] || "Terraria refused that");
  }
  function clear() {
    if (keys) { keys = null; drawKeys(); }
    state = null; boxes = {}; sheet = null; waiting = 0; crafting = false; recipes = null; recipe = null; guide = null; openChest = -1; talker = -1; hidden = []; locked = []; extras = {};
    people = null; room = null; banners = null; beasts = null; peoplePart = "town"; chat = null; chatLines = []; emotes = null; lastHealth = null; drag = null;
    asked.clear(); fontAsked = -1e9;
    closeTip(); markDrag(); drawSheet(); drawChat();
    map.reset();
  }
  const bySlot = (items) => new Map(items.map((item) => [item.slot, item]));
  function takeState(m) {
    const fresh = !state;
    state = m; idle = null; stateAt = performance.now();
    askBasics();
    if (Array.isArray(m.inventory)) { const trash = itemAt("inventory", TRASH); boxes.inventory = bySlot(m.inventory); if (trash) boxes.inventory.set(TRASH, trash); }
    if (Array.isArray(m.trash) && boxes.inventory) { if (m.trash[0]) boxes.inventory.set(TRASH, m.trash[0]); else boxes.inventory.delete(TRASH); }
    for (const [key, box] of [["equipment", "armor"], ["dyes", "dye"], ["misc", "miscEquips"], ["miscDyes", "miscDyes"]]) if (Array.isArray(m[key])) boxes[box] = bySlot(m[key]);
    // Sent only now and then.
    if (Array.isArray(m.hiddenAccessories)) hidden = m.hiddenAccessories;
    if (Array.isArray(m.lockedSlots)) locked = m.lockedSlots;
    for (const key of ["loadout", "loadouts", "pet", "light"]) if (m[key] !== undefined) extras[key] = m[key];
    if (Array.isArray(m.chest)) { boxes.chest = bySlot(m.chest); chestSize = m.chestSize || 40; $("chest").classList.toggle("scroll", chestSize > 40); }
    else if (m.chestId !== openChest) boxes.chest = new Map();
    boxes.shop = bySlot(list(m.shop && m.shop.items));
    map.setWorld(m.worldId || "");
    scene.update(m);
    if (fresh && m.hudControl && m.hudHidden !== (wantHud === "hide")) send("hud", { on: wantHud === "hide" });
    followGame();
    if (fresh) show(tab);
  }
  function receive(line) {
    let m;
    try { m = JSON.parse(line); } catch (_) { return; }
    if (!m || m.version !== 1) return;
    if (m.kind === "state") takeState(m);
    else if (m.kind === "idle") { clear(); idle = m; stateAt = performance.now(); }
    else if (m.kind === "icon") return addIcon(m);
    else if (m.kind === "font") { if (!fontReady) { fontReady = true; window.gameFont(m).catch(() => { /* the system font stays */ }); } return; }
    else if (m.kind === "map") return map.accept(m);
    else if (m.kind === "map_patch") return map.patch(m);
    else if (m.kind === "map_pos") return map.position(m);
    else if (m.kind === "map_npcs") return map.npcs(list(m.npcs));
    else if (m.kind === "map_tile") return map.tile(m);
    else if (m.kind === "item_details") {
      if (sheet && sheet.what === "item" && m.requestId === sheet.id) sheet.details = m;
      if (tip && m.requestId === tip.id) { tip.details = m; drawTip(); }
    } else if (m.kind === "recipes") {
      if (m.requestId !== recipeId) return;
      recipes = list(m.recipes);
      if (recipe) { const row = recipes.find((r) => r.recipe === recipe.row.recipe); if (row) recipe.row = row; else { recipe = null; crafting = false; } }
      if (!recipe && recipes.length && tab === "craft" && craftPart === "recipes") pickRecipe(recipes[0]);
    } else if (m.kind === "recipe_details") { if (recipe && m.requestId === recipe.id) recipe.info = m; }
    else if (m.kind === "recipe_lookup") { if (guide && m.requestId === guideId) { guide.makes = list(m.makes); guide.uses = list(m.uses); } }
    else if (m.kind === "item_search") { if (m.requestId === foundId) found = list(m.items); }
    else if (m.kind === "banners") { if (m.requestId === bannersId) banners = list(m.banners); }
    else if (m.kind === "people") { if (m.requestId === peopleId) people = list(m.people); }
    else if (m.kind === "housing_result") { if (m.requestId === roomId) { room = m; askPeople(); } }
    else if (m.kind === "bestiary") {
      if (m.requestId !== beastsId || !beasts) return;
      const names = list(m.habitats);
      beasts.rows.push(...list(m.entries).map(([id, type_, , unlock, kills, what, name, places]) => ({ id, type: type_, unlock, kills, kind: what, name, places: places.map((i) => names[i]) })));
      Object.assign(beasts, { known: m.known, total: m.total, more: m.more });
      if (m.more) askBeasts(m.page + 1);
    } else if (m.kind === "bestiary_entry") { if (sheet && sheet.what === "beast" && m.requestId === sheet.id) sheet.details = m; }
    else if (m.kind === "chat_log") { if (m.requestId === chatId) chatLines = list(m.lines); }
    else if (m.kind === "emotes") { if (m.requestId === emotesId) emotes = list(m.groups); }
    else if (m.kind === "inventory_result") result(m);
    else if (m.kind === "hotbar_result") { if (!m.allowed) toast("Terraria is still using the current item"); }
    else if (m.kind === "controller") { if (state && m.action === "next_tab") { const tabs = visibleTabs(); show(tabs[(tabs.indexOf(tab) + 1) % tabs.length]); } return; }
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
  setInterval(refresh, 2000);
  window.addEventListener("resize", () => { if (state && tab === "map") map.show(true); schedule(); });
  render();
})();

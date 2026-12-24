// Draws the desktop window. All work happens in background.js.
const main = overwolf.windows.getMainWindow();
/** @type {any} */
const app = /** @type {any} */ (main).core;
/** @type {(selector: string) => any} */
const $ = selector => document.querySelector(selector);
const TYPE_NAMES = { plugins: "Plugin mod", paks: "Pak mod", blueprints: "Blueprint mod", ue4ss: "UE4SS mod" };
const WAITING_NAMES = { install: "Will be installed", enable: "Will be turned on", disable: "Will be turned off", delete: "Will be deleted" };
let page = "installed";
let selected = ""; // key of the chosen row
let searchText = "";
let found = []; // search results so far
let drawing = 0; // only the newest drawing may finish

// Mod names and descriptions come from strangers, so they only ever go in as text, never as HTML.
function el(tag, props = {}, ...children) {
  const node = Object.assign(document.createElement(tag), props);
  node.append(...children.filter(c => c != null));
  return node;
}

function say(text, isError = false) {
  $("#message").textContent = text;
  $("#message").classList.toggle("error", isError);
}

async function run(work) {
  try { await work(); } catch (error) { say(error.message, true); }
}

// Disables the button while its work runs, and shows the result or the error.
async function press(button, work, doneText) {
  button.disabled = true;
  say(button.textContent + "…");
  try {
    const done = await work();
    say(done === false ? "" : done?.waiting ? "Ready. This happens when you close the game." : doneText);
  } catch (error) {
    say(error.message, true);
  }
  button.disabled = false;
}

function action(label, work, doneText, className = "") {
  return el("button", { type: "button", textContent: label, className, onclick: e => press(e.currentTarget, work, doneText) });
}

// The safe answer has the focus, and Escape gives it too.
function confirmDialog(text, yes, no, className) {
  const form = el("form", { method: "dialog" },
    el("p", { textContent: text }),
    el("div", { className: "row end", style: "margin-top: 16px" },
      el("button", { value: "no", textContent: no, autofocus: true }),
      el("button", { value: "yes", textContent: yes, className })));
  const dialog = el("dialog", { ariaLabel: text }, form);
  document.body.append(dialog);
  dialog.showModal();
  return new Promise(resolve => {
    // Not from "close": that waits for the next drawn frame, which takes seconds in a throttled window.
    form.addEventListener("submit", event => resolve(event.submitter.value === "yes"));
    dialog.addEventListener("close", () => {
      dialog.remove();
      resolve(false); // Escape; does nothing after a button
    });
  });
}

// ---- List on the left, details of the chosen row on the right ----

// rows: { key, name, info, badge, logo, off, card() }
function drawRows(rows, emptyText) {
  const current = rows.find(r => r.key === selected) || rows[0];
  selected = current?.key ?? "";
  const focused = /** @type {any} */ (document.activeElement)?.dataset.key;
  $("#list").replaceChildren(...rows.map(row => {
    const button = el("button", {
      type: "button", className: row.off ? "mod off" : "mod", ariaPressed: String(row === current),
      onclick: () => {
        selected = row.key;
        for (const other of $("#list").children) other.ariaPressed = String(other === button);
        $("#card").replaceChildren(...row.card());
      },
    },
      row.logo ? el("img", { src: row.logo, alt: "" }) : el("i"),
      el("span", {}, row.name, el("small", { textContent: row.info })),
      el("b", { textContent: row.badge }));
    button.dataset.key = row.key;
    return button;
  }));
  if (!rows.length) $("#list").append(el("p", { className: "soft", textContent: emptyText }));
  $("#card").replaceChildren(...(current ? current.card() : []));
  // Drawing again must not throw keyboard users back to the top.
  if (focused) [...$("#list").children].find(b => b.dataset.key === focused)?.focus();
}

const load = () => app.state().gameDir ? Promise.all([app.installed(), app.waiting(), app.deleted()]) : Promise.resolve([[], [], []]);
const changeFor = (waiting, mod) => waiting.find(c => c.key === mod.id || c.action === "install" && c.modId && c.modId === mod.modId);

function waitingCard(change) {
  return [
    el("p", { textContent: WAITING_NAMES[change.action] + (app.state().gameRunning ? " when you close the game." : ".") }),
    change.error ? el("p", { className: "error", textContent: "Last try failed: " + change.error }) : null,
    el("div", { className: "row" }, action("Cancel this change", () => app.cancel(change.key), `The change to ${change.name} is cancelled.`)),
  ].filter(Boolean);
}

async function drawInstalled(turn) {
  const [mods, waiting, deleted] = await load();
  if (turn !== drawing) return;
  $("#deleted").hidden = !deleted.length;
  $("#deleted ul").replaceChildren(...deleted.map(d => el("li", {}, el("span", { textContent: d.name }),
    action("Restore", () => app.restore(d.key), `${d.name} is restored.` + (app.state().gameRunning ? " Restart the game to load it." : "")))));

  const rows = mods.map(mod => {
    const change = changeFor(waiting, mod);
    const info = [TYPE_NAMES[mod.type], mod.version, mod.enabled ? "" : "Off"].filter(Boolean).join(" · ");
    return {
      key: mod.id, name: mod.name, info, off: !mod.enabled, badge: change ? "Waiting" : mod.updateFileId ? "Update" : "",
      card: () => [
        el("h2", { textContent: mod.name }),
        el("p", { className: "soft", textContent: info }),
        ...(change ? waitingCard(change) : mod.readOnly ? [el("p", { textContent: "UE4SS manages this mod. Change it there." })] : [el("div", { className: "row" },
          mod.updateFileId ? action("Update", () => app.install(mod.modId, mod.updateFileId), `${mod.name} is updated.`, "go") : null,
          action(mod.enabled ? "Turn off" : "Turn on", () => app.setEnabled(mod.id, !mod.enabled), `${mod.name} is ${mod.enabled ? "off" : "on"}.`),
          mod.modId ? action("Website", () => app.openMod(mod.modId), "") : null,
          action("Delete", async () => await confirmDialog(`Delete ${mod.name}? You can restore it for 30 days, under Deleted mods.`, "Delete", "Keep", "danger")
            && app.uninstall(mod.id), `${mod.name} is deleted.`, "danger"))]),
      ],
    };
  });
  // New mods that are not in the list yet.
  for (const change of waiting.filter(c => !mods.some(m => changeFor([c], m))))
    rows.unshift({ key: change.key, name: change.name, info: WAITING_NAMES[change.action], off: true, badge: "Waiting",
      card: () => [el("h2", { textContent: change.name }), ...waitingCard(change)] });
  drawRows(rows, app.state().gameDir ? "No mods installed yet. Find some under Browse." : "Subnautica 2 was not found. Choose its folder below, or start the game once.");
}

// ---- Browse ----

async function drawBrowse(turn, more = false) {
  if (more || !found.length) {
    const { data, pagination } = await app.search(searchText, more ? found.length : 0);
    if (turn !== drawing) return;
    found = more ? [...found, ...data] : data;
    $("#more").hidden = !data.length || found.length >= pagination.totalCount;
  }
  const [mods, waiting] = await load();
  if (turn !== drawing) return;
  drawRows(found.map(mod => {
    const installed = mods.find(m => m.modId === mod.id);
    const change = waiting.find(c => c.modId === mod.id);
    const by = "by " + mod.authors.map(a => a.name).join(", ");
    return {
      key: String(mod.id), name: mod.name, info: by, logo: mod.logo?.thumbnailUrl,
      badge: change ? "Waiting" : installed?.updateFileId ? "Update" : installed ? "Installed" : "",
      card: () => [
        el("h2", { textContent: mod.name }),
        el("p", { className: "soft", textContent: `${by} · ${mod.downloadCount.toLocaleString()} downloads · updated ${new Date(mod.dateReleased).toLocaleDateString()}` }),
        el("p", { textContent: mod.summary }),
        ...(change ? waitingCard(change) : []),
        el("div", { className: "row" },
          change || installed && !installed.updateFileId ? null
            : installed ? action("Update", () => app.install(mod.id, installed.updateFileId), `${mod.name} is updated.`, "go")
            : action("Install", () => app.install(mod.id), `${mod.name} is installed.`, "go"),
          el("button", { type: "button", textContent: "Website", onclick: () => app.openUrl(mod.links.websiteUrl) })),
      ],
    };
  }), "No mods found.");
}

// ---- Settings ----

function input(entry, value) {
  const common = { name: entry.key };
  switch (entry.type) {
    case "bool": return el("input", { ...common, type: "checkbox", checked: value === true });
    case "number": return el("input", { ...common, type: "number", required: true, min: entry.min ?? "", max: entry.max ?? "", step: entry.step ?? "any", value });
    case "choice": return el("select", common, ...(entry.options || []).map(o => el("option", { value: o, textContent: o, selected: o === value })));
    default: return el("input", { ...common, type: "text", value: value ?? "" });
  }
}

function settingsForm(config) {
  const { mod, schema } = config;
  const entries = (schema.entries || []).filter(e => e && typeof e.key === "string");
  const fields = from => entries.map(e => el("label", {},
    el("span", {}, e.label || e.key, e.description ? el("small", { textContent: e.description }) : null),
    input(e, from[e.key] ?? e.default)));
  const body = el("div", {}, ...fields(config.values));
  return el("form", {
    onsubmit: event => {
      event.preventDefault();
      const form = event.currentTarget;
      // Starts from the saved values, so a setting the mod doesn't list right now is kept.
      const values = { ...config.values };
      for (const e of entries) {
        const field = form.elements.namedItem(e.key);
        values[e.key] = e.type === "bool" ? field.checked : e.type === "number" ? field.valueAsNumber : field.value;
      }
      run(async () => {
        await app.saveConfig(mod, values);
        config.values = values;
        say(`${schema.title || mod} is saved.`);
      });
    },
  },
  el("h2", { textContent: schema.title || mod }), body,
  el("div", { className: "row" },
    el("button", { className: "go", textContent: "Save" }),
    el("button", { type: "button", textContent: "Fill in defaults", onclick: () => body.replaceChildren(...fields({})) })));
}

async function drawSettings(turn) {
  const configs = await app.configs();
  if (turn !== drawing) return;
  drawRows(configs.map(c => ({ key: c.mod, name: c.schema.title || c.mod, info: `${(c.schema.entries || []).length} settings`, badge: "", card: () => [settingsForm(c)] })),
    "No settings yet. They appear here after you play with a mod that shares its settings.");
}

// ---- Bar, offer and mod sets ----

async function drawBar() {
  const { gameDir, gameRunning } = app.state();
  $("#game").textContent = gameDir || "Subnautica 2 folder not found";
  for (const id of ["setsButton", "safe", "play"]) $("#" + id).disabled = !gameDir || id !== "setsButton" && gameRunning;
  const waiting = gameDir ? await app.waiting() : [];
  $("#state").textContent = (gameRunning ? "Game is running. " : "")
    + (waiting.length ? `${waiting.length} change${waiting.length > 1 ? "s" : ""} waiting` + (gameRunning ? " until you close it" : "") : "No changes waiting");
  $("#retry").hidden = gameRunning || !waiting.length;
  $("#offer").hidden = !gameDir || !!localStorage.getItem("noMenu") || !await app.menuMissing();
}

function drawSets() {
  const names = Object.keys(app.sets());
  $("#sets ul").replaceChildren(...names.map(name => el("li", {},
    el("span", { textContent: name }),
    el("button", { textContent: "Use", onclick: () => setsRun(async () => {
      const { waiting, missing } = await app.useSet(name);
      $("#sets").close();
      say(`${name} is ${waiting ? "ready. This happens when you close the game." : "on."}` + (missing ? ` Mods of this set that are no longer installed: ${missing}.` : ""));
    }) }),
    el("button", { className: "danger", textContent: "Delete", ariaLabel: `Delete set ${name}`, onclick: () => { app.deleteSet(name); drawSets(); } }))));
  if (!names.length) $("#sets ul").append(el("li", { className: "soft", textContent: "No sets yet." }));
  $("#sets .error").textContent = "";
}

// The message bar is behind the dialog, so errors go inside it.
async function setsRun(work) {
  try { await work(); } catch (error) { $("#sets .error").textContent = error.message; }
}

$("#setsButton").onclick = () => { drawSets(); $("#sets").showModal(); };
$("#setsClose").onclick = () => $("#sets").close();
$("#sets form").addEventListener("submit", event => {
  event.preventDefault();
  const field = event.currentTarget.elements.name;
  setsRun(async () => {
    const name = field.value.trim();
    if (!name) throw new Error("Give the set a name.");
    if (Object.hasOwn(app.sets(), name)) throw new Error("There is already a set with this name.");
    await app.saveSet(name);
    field.value = "";
    drawSets();
  });
});
$("#noMenu").onclick = () => { localStorage.setItem("noMenu", "1"); $("#offer").hidden = true; };
$("#addMenu").onclick = e => press(e.currentTarget, app.addMenu, "The Mods menu is in the game now.");
$("#retry").onclick = e => press(e.currentTarget, async () => {
  const { waiting } = await app.apply();
  if (waiting.length) throw new Error(waiting.map(c => `${c.name}: ${c.error}`).join(" "));
}, "All changes are made.");
$("#play").onclick = e => press(e.currentTarget, () => app.play(false), "Starting Subnautica 2.").then(drawBar);
$("#safe").onclick = async e => {
  const button = e.currentTarget;
  if (await confirmDialog("Start the game once with all mods off? They are turned on again when you close it. Mods from UE4SS stay on. Saves that need a mod may not load properly, so don't save over them.", "Start without mods", "Cancel", "go"))
    press(button, () => app.play(true), "The game is starting without mods. They come back when you close it.").then(drawBar);
};
$("#choose").onclick = () => run(app.chooseGame);

// ---- Pages and window ----

const DRAW = { installed: drawInstalled, browse: drawBrowse, settings: drawSettings };
const draw = (...args) => { const turn = ++drawing; return run(() => DRAW[page](turn, ...args)); };

function show(name) {
  page = name;
  selected = "";
  say("");
  for (const button of document.querySelectorAll("nav button")) {
    const current = /** @type {HTMLElement} */ (button).dataset.page === name;
    current ? button.setAttribute("aria-current", "page") : button.removeAttribute("aria-current");
  }
  $("#search").hidden = name !== "browse";
  $("#more").hidden = true;
  $("#deleted").hidden = true;
  $("#list").replaceChildren();
  $("#card").replaceChildren();
  found = [];
  draw();
}

for (const button of document.querySelectorAll("nav button"))
  button.addEventListener("click", () => show(/** @type {HTMLElement} */ (button).dataset.page));
$("#search").addEventListener("submit", event => {
  event.preventDefault();
  searchText = event.currentTarget.elements.text.value.trim();
  show("browse");
});
$("#more").onclick = () => draw(true);

const onChanged = () => {
  run(drawBar);
  // Settings are left alone, so a change elsewhere never wipes what someone is typing.
  if (page !== "settings") draw();
};
main.addEventListener("changed", onChanged);
window.addEventListener("unload", () => main.removeEventListener("changed", onChanged));

overwolf.windows.getCurrentWindow(({ window: { id } }) => {
  $("#titlebar").addEventListener("mousedown", event => {
    if (!event.target.closest("button")) overwolf.windows.dragMove(id);
  });
  $("#minimize").onclick = () => overwolf.windows.minimize(id);
  $("#close").onclick = () => {
    if (app.state().gameRunning) overwolf.windows.close(id); // keep answering the game
    else main.close();
  };
});

run(drawBar);
show("installed");

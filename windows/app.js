// Draws the desktop and the in-game window. All work happens in background.js.
const main = overwolf.windows.getMainWindow();
/** @type {any} */
const app = /** @type {any} */ (main).core;
/** @type {(selector: string) => any} */
const $ = selector => document.querySelector(selector);
const TYPE_NAMES = { plugins: "Plugin mod", paks: "Pak mod", blueprints: "Blueprint mod", ue4ss: "UE4SS mod" };
let page = "installed";
let updates = {};
let searchText = "";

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

// A button that is disabled while its work runs, and shows the result or the error.
function action(label, work, doneText, className = "") {
  return el("button", {
    type: "button", textContent: label, className,
    onclick: async e => {
      const button = e.currentTarget;
      button.disabled = true;
      say(label + "…");
      try {
        const done = await work();
        say(done === false ? "" : doneText + (app.state().gameRunning ? " Restart the game to apply it." : ""));
        if (label === "Install" && done !== false) { button.textContent = "Installed"; return; }
      } catch (error) {
        say(error.message, true);
      }
      button.disabled = false;
    },
  });
}

// The safe answer has the focus, and Escape gives it too.
function confirmDialog(text, yes, no, className) {
  const form = el("form", { method: "dialog" },
    el("p", { textContent: text }),
    el("div", { className: "actions" },
      el("button", { value: "no", textContent: no, autofocus: true }),
      el("button", { value: "yes", textContent: yes, className })));
  const dialog = el("dialog", { ariaLabel: text }, form);
  document.body.append(dialog);
  dialog.showModal();
  const answer = new Promise(resolve => {
    // Not from "close": that waits for the next drawn frame, which takes seconds in a throttled window.
    form.addEventListener("submit", event => resolve(event.submitter.value === "yes"));
    dialog.addEventListener("close", () => {
      dialog.remove();
      resolve(false); // Escape or timeout; does nothing after a button
    });
  });
  return { dialog, answer };
}

function askDelete(name) {
  return confirmDialog(`Delete ${name}? Its files are removed from your game folder and can't be restored.`, "Delete", "Keep", "danger").answer;
}

// A mod in the game wants to install another mod.
let shownQuestion = null;
let questionDialog = null;
function drawQuestion() {
  const question = app.question();
  if (question === shownQuestion) return;
  shownQuestion = question;
  questionDialog?.close(); // answered or timed out
  questionDialog = null;
  if (!question) return;
  const { dialog, answer } = confirmDialog(
    `A mod in your game wants to install ${question.modName} from CurseForge, with any mods it needs. Allow this?`, "Install", "Don't install", "primary");
  questionDialog = dialog;
  answer.then(question.answer);
}

// ---- Installed ----

async function drawInstalled() {
  const list = $("#installed .mods");
  const mods = app.state().gameDir ? await app.installed() : [];
  const rows = () => mods.map(mod => el("li", {},
    el("div", { className: "text" },
      el("strong", { textContent: mod.name }), " ", el("span", { className: "muted", textContent: mod.version }),
      el("div", { className: "muted", textContent: TYPE_NAMES[mod.type] + (mod.enabled ? "" : " · disabled") + (mod.readOnly ? " · managed by UE4SS" : "") })),
    updates[mod.modId] ? action("Update", () => app.install(mod.modId, updates[mod.modId]), `${mod.name} is updated.`, "primary") : null,
    mod.readOnly ? null : action(mod.enabled ? "Disable" : "Enable", () => app.setEnabled(mod.id, !mod.enabled), `${mod.name} is ${mod.enabled ? "disabled" : "enabled"}.`),
    mod.readOnly ? null : action("Delete", async () => await askDelete(mod.name) && app.uninstall(mod.id), `${mod.name} is deleted.`, "danger")));
  const empty = app.state().gameDir ? "No mods installed yet. Find some under Browse." : "Subnautica 2 was not found. Choose its folder below, or start the game once.";
  list.replaceChildren(...(mods.length ? rows() : [el("li", { className: "empty", textContent: empty })]));

  // The list also works offline; updates are an extra.
  try { updates = await app.updates(mods); } catch { return; }
  if (Object.keys(updates).length) list.replaceChildren(...rows());
}

// ---- Browse ----

async function drawBrowse(index = 0) {
  const list = $("#browse .mods");
  const { data, pagination } = await app.search(searchText, index);
  const installed = app.state().gameDir ? await app.installed() : [];
  const rows = data.map(mod => el("li", {},
    mod.logo ? el("img", { src: mod.logo.thumbnailUrl, alt: "" }) : null,
    el("div", { className: "text" },
      el("strong", { textContent: mod.name }), " ",
      el("span", { className: "muted", textContent: "by " + mod.authors.map(a => a.name).join(", ") }),
      el("div", { textContent: mod.summary }),
      el("div", { className: "muted", textContent: mod.downloadCount.toLocaleString() + " downloads" })),
    el("button", { type: "button", textContent: "Website", onclick: () => app.openUrl(mod.links.websiteUrl) }),
    installed.some(m => m.modId === mod.id)
      ? el("button", { type: "button", textContent: "Installed", disabled: true })
      : action("Install", () => app.install(mod.id), `${mod.name} is installed.`, "primary")));
  if (index === 0) list.replaceChildren();
  list.append(...rows);
  if (!list.children.length) list.append(el("li", { className: "empty", textContent: "No mods found." }));
  const next = index + data.length;
  $("#more").hidden = next >= pagination.totalCount;
  $("#more").onclick = () => run(() => drawBrowse(next));
}

// ---- Configs ----

function input(entry, value) {
  const common = { name: entry.key };
  switch (entry.type) {
    case "bool": return el("input", { ...common, type: "checkbox", checked: value === true });
    case "number": return el("input", { ...common, type: "number", required: true, min: entry.min ?? "", max: entry.max ?? "", step: entry.step ?? "any", value });
    case "choice": return el("select", common, ...(entry.options || []).map(o => el("option", { value: o, textContent: o, selected: o === value })));
    default: return el("input", { ...common, type: "text", value: value ?? "" });
  }
}

function configForm({ mod, schema, values }) {
  const entries = (schema.entries || []).filter(e => e && typeof e.key === "string");
  const fields = from => entries.map(e => el("label", {},
    el("span", {}, e.label || e.key, e.description ? el("small", { textContent: e.description }) : null),
    input(e, from[e.key] ?? e.default)));
  const body = el("div", {}, ...fields(values));
  return el("form", {
    onsubmit: async event => {
      event.preventDefault();
      const form = event.currentTarget;
      // Starts from the saved values, so a setting the mod doesn't list right now is kept.
      const saved = { ...values };
      for (const e of entries) {
        const field = form.elements.namedItem(e.key);
        saved[e.key] = e.type === "bool" ? field.checked : e.type === "number" ? field.valueAsNumber : field.value;
      }
      try {
        await app.saveConfig(mod, saved);
        values = saved;
        say(`${schema.title || mod} is saved.`);
      } catch (error) { say(error.message, true); }
    },
  },
  el("h2", { textContent: schema.title || mod }), body,
  el("div", { className: "actions" },
    el("button", { className: "primary", textContent: "Save" }),
    el("button", { type: "button", textContent: "Fill in defaults", onclick: () => body.replaceChildren(...fields({})) })));
}

async function drawConfigs() {
  const configs = await app.configs();
  $("#configs").replaceChildren(...(configs.length ? configs.map(configForm)
    : [el("p", { className: "empty", textContent: "No configs yet. They appear here after you play with a mod that uses the SN2 API mod." })]));
}

// ---- Pages and window ----

const DRAW = { installed: drawInstalled, browse: () => drawBrowse(), configs: drawConfigs };

async function run(work) {
  try { await work(); } catch (error) { say(error.message, true); }
}

function drawGame() {
  $("#game").textContent = app.state().gameDir || "Subnautica 2 folder not found";
}

function show(name) {
  page = name;
  say("");
  for (const button of document.querySelectorAll("nav button")) {
    const current = /** @type {HTMLElement} */ (button).dataset.page === name;
    current ? button.setAttribute("aria-current", "page") : button.removeAttribute("aria-current");
  }
  for (const section of document.querySelectorAll("section")) section.hidden = section.id !== name;
  run(DRAW[name]);
}

for (const button of document.querySelectorAll("nav button"))
  button.addEventListener("click", () => show(/** @type {HTMLElement} */ (button).dataset.page));
$("#search").addEventListener("submit", event => {
  event.preventDefault();
  searchText = event.currentTarget.elements.text.value.trim();
  run(() => drawBrowse());
});
$("#choose").addEventListener("click", () => run(app.chooseGame));

let windowName = "";
const onChanged = () => {
  drawGame();
  if (windowName === "in_game") drawQuestion();
  // Configs are left alone, so a change elsewhere never wipes what someone is typing.
  if (page === "installed") run(drawInstalled);
};
main.addEventListener("changed", onChanged);
window.addEventListener("unload", () => main.removeEventListener("changed", onChanged));

overwolf.windows.getCurrentWindow(result => {
  const { id, name } = result.window;
  windowName = name;
  if (name === "in_game") drawQuestion(); // this window may have been opened for the question
  $("#titlebar").addEventListener("mousedown", event => {
    if (!event.target.closest("button")) overwolf.windows.dragMove(id);
  });
  $("#minimize").hidden = name === "in_game";
  $("#minimize").onclick = () => overwolf.windows.minimize(id);
  $("#close").onclick = () => {
    if (name === "in_game") overwolf.windows.hide(id);
    else if (app.state().gameRunning) overwolf.windows.close(id); // keep answering the game
    else main.close();
  };
});

drawGame();
show("installed");

// Runs as long as the app does. Holds all logic; app.js only draws it and calls window.core.
const GAME_CLASS_ID = 27936; // Subnautica 2 in Overwolf's game list
const API = "https://sn2-mods.schonhagearam.workers.dev"; // proxy/worker.js: adds the CurseForge API key
const GAME_ID = 99704; // Subnautica 2 on CurseForge
const REQUIRED_DEPENDENCY = 3; // CurseForge FileRelationType
const POPULARITY = 2; // CurseForge ModsSearchSortField

let plugin;
let gameDir = localStorage.getItem("gameDir");
let gameRunning = false;
let polling = false;

// ---- Overwolf and plugin calls as promises ----

function ow(fn, ...args) {
  return new Promise((resolve, reject) =>
    fn(...args, result => (result.success ? resolve(result) : reject(new Error(result.error || "Overwolf call failed")))));
}

function callPlugin(method, ...args) {
  return new Promise((resolve, reject) => {
    if (!plugin) return reject(new Error("The app's file plugin did not load. Restart the app."));
    plugin[method](...args, json => {
      const result = JSON.parse(json);
      result.ok ? resolve(result.data) : reject(new Error(result.message));
    });
  });
}

function requireGame() {
  if (!gameDir) throw new Error("Choose your Subnautica 2 folder first.");
  return gameDir;
}

function setGame(dir) {
  gameDir = dir;
  localStorage.setItem("gameDir", dir);
  apply().catch(console.error);
}

// Carries out the waiting changes if the game is closed, and refreshes installed.json for the game either way.
async function apply(wait = false) {
  try { return await callPlugin("Apply", requireGame(), wait); } finally { changed(); }
}

// Every change waits in the plugin's queue; with the game closed that is only for a moment.
async function change(work) {
  let result;
  // Also after a failure: a dependency may already be waiting.
  try { await work(); } finally { result = await apply(); }
  if (result.running) return { waiting: true };
  const failed = result.waiting.filter(c => c.error);
  if (failed.length) throw new Error(failed.map(c => `${c.name}: ${c.error}`).join(" "));
  return { waiting: false };
}

// Tells the open windows to redraw.
function changed() {
  window.dispatchEvent(new Event("changed"));
}

// ---- CurseForge ----

async function curseForge(path, body) {
  const response = await fetch(API + path, {
    method: body ? "POST" : "GET",
    headers: { Accept: "application/json", ...(body && { "Content-Type": "application/json" }) },
    body: body && JSON.stringify(body),
  });
  if (!response.ok) throw new Error(`CurseForge answered with error ${response.status}.`);
  return response.json();
}

async function getMod(modId) {
  const { data: mod } = await curseForge(`/v1/mods/${modId}`);
  if (mod.gameId !== GAME_ID) throw new Error("This mod is not for Subnautica 2.");
  return mod;
}

async function installMod(modId, fileId, seen = new Set()) {
  if (seen.has(modId)) return;
  seen.add(modId);
  const game = requireGame();
  const mod = await getMod(modId);
  const { data: file } = await curseForge(`/v1/mods/${modId}/files/${fileId || mod.mainFileId}`);
  if (!file.downloadUrl) throw new Error(`The author of ${mod.name} only allows downloads on the CurseForge website.`);

  // The game refuses to load a plugin mod whose dependency is missing, so those go first.
  const waiting = (await callPlugin("ListWaiting", game)).filter(c => c.action === "install");
  const present = [...await callPlugin("ListMods", game), ...waiting];
  for (const dependency of file.dependencies || [])
    if (dependency.relationType === REQUIRED_DEPENDENCY && !present.some(m => m.modId === dependency.modId))
      await installMod(dependency.modId, 0, seen);
  await callPlugin("Install", game, file.downloadUrl, modId, file.id, mod.name);
}

// Tells the plugin which files are newest, so the app and the game can both show updates.
async function checkUpdates() {
  const modIds = (await callPlugin("ListMods", requireGame())).filter(m => m.modId).map(m => m.modId);
  if (!modIds.length) return;
  const { data } = await curseForge("/v1/mods", { modIds });
  await callPlugin("SetUpdates", requireGame(), JSON.stringify(Object.fromEntries(data.map(m => [m.id, m.mainFileId]))));
  changed();
}

function storeSets(sets) {
  localStorage.setItem("sets", JSON.stringify(sets));
}

// ---- Used by the window ----

const core = {
  state: () => ({ gameDir, gameRunning }),
  installed: () => callPlugin("ListMods", requireGame()),
  waiting: () => callPlugin("ListWaiting", requireGame()),
  deleted: () => callPlugin("ListDeleted", requireGame()),
  install: (modId, fileId = 0) => change(() => installMod(modId, fileId)),
  setEnabled: (id, enabled) => change(() => callPlugin("SetEnabled", requireGame(), id, enabled)),
  uninstall: id => change(() => callPlugin("Uninstall", requireGame(), id)),
  cancel: async key => { await callPlugin("Cancel", requireGame(), key); changed(); },
  restore: async key => { await callPlugin("Restore", requireGame(), key); changed(); },
  configs: () => callPlugin("ListConfigs"),
  saveConfig: (mod, values) => callPlugin("SaveConfig", mod, JSON.stringify(values)),

  menuMissing: async () => {
    const [mods, waiting] = await Promise.all([core.installed(), core.waiting()]);
    return !mods.some(m => m.id === "plugins/ModMenuSN2") && !waiting.some(c => c.key === "install/0");
  },
  addMenu: () => change(() => callPlugin("InstallMenu", requireGame())),
  checkUpdates,
  apply,
  play: withoutMods => callPlugin("Play", requireGame(), withoutMods),

  // Mod sets: { name: [mod id, ...] }, the mods that are on in that set.
  sets: () => JSON.parse(localStorage.getItem("sets") || "{}"),
  saveSet: async name => {
    const [mods, waiting] = await Promise.all([core.installed(), core.waiting()]);
    const action = id => waiting.find(c => c.key === id)?.action;
    const on = mods.filter(m => !m.readOnly && (m.enabled ? !["disable", "delete"].includes(action(m.id)) : action(m.id) === "enable"));
    storeSets({ ...core.sets(), [name]: on.map(m => m.id) });
  },
  deleteSet: name => {
    const { [name]: _, ...rest } = core.sets();
    storeSets(rest);
  },
  // Resolves with how many mods of the set are no longer installed.
  useSet: async name => {
    const ids = core.sets()[name];
    const [mods, waiting] = await Promise.all([core.installed(), core.waiting()]);
    const deleting = waiting.filter(c => c.action === "delete").map(c => c.key);
    const result = await change(async () => {
      for (const mod of mods)
        if (!mod.readOnly && !deleting.includes(mod.id)) await callPlugin("SetEnabled", requireGame(), mod.id, ids.includes(mod.id));
    });
    return { ...result, missing: ids.filter(id => !mods.some(m => m.id === id)).length };
  },
  openMod: async modId => core.openUrl((await getMod(modId)).links.websiteUrl),
  search: async (text, index) => {
    const query = new URLSearchParams({
      gameId: String(GAME_ID), searchFilter: text, index: String(index), pageSize: "20",
      sortField: String(POPULARITY), sortOrder: "desc",
    });
    return curseForge(`/v1/mods/search?${query}`);
  },
  chooseGame: async () => {
    const { path } = await ow(overwolf.utils.openFolderPicker, gameDir || "");
    if (path) setGame(await callPlugin("ResolveGame", path));
  },
  openUrl: url => overwolf.utils.openUrlInDefaultBrowser(url),
};
/** @type {any} */ (window).core = core;

// ---- Requests from the in-game menu (docs/PROTOCOL.md) ----

async function answerRequest() {
  // shortcut: checks once a second while the game runs, use a file watcher if the mod needs faster answers
  if (!gameRunning || polling) return;
  polling = true;
  try {
    const request = await callPlugin("ReadRequest");
    if (request) await handleRequest(request);
  } catch (e) {
    console.error("Request from the game failed", e);
  } finally {
    polling = false;
  }
}

// Any mod can write a request, so the player always hears about it. Nothing changes before a restart and all of it can be undone.
function notify(text) {
  overwolf.notifications.showToastNotification({ header: "SN2 Mod Manager", texts: [text], buttons: [{ id: "open", text: "Open the app" }] },
    result => { if (!result.success) console.warn("No notification", result.error); }); // Overwolf shows none for an unpacked app
}

async function handleRequest({ requestId, action, modId, fileId, id, enabled, key }) {
  const reply = status => callPlugin("WriteStatus", JSON.stringify({ protocol: 1, requestId, ...status }));
  const installedName = async () => {
    const mod = (await core.installed()).find(m => m.id === id);
    if (!mod) throw new Error("This mod is not installed: " + id);
    return mod.name;
  };
  const make = async (text, work) => {
    const data = await work();
    notify(text + (data.waiting ? " when you close the game." : "."));
    return data;
  };
  try {
    let data = null;
    if (!["ping", "list", "cancel"].includes(action)) await reply({ state: "working" });
    if (action === "list") data = await core.installed();
    else if (action === "install") {
      if (!Number.isInteger(modId) || modId <= 0) throw new Error("modId is missing.");
      const { name } = await getMod(modId);
      data = await make(`${name} will be installed`, () => core.install(modId, Number.isInteger(fileId) ? fileId : 0));
    } else if (action === "setEnabled") {
      if (typeof enabled !== "boolean") throw new Error("enabled is missing.");
      data = await make(`${await installedName()} will be turned ${enabled ? "on" : "off"}`, () => core.setEnabled(id, enabled));
    } else if (action === "delete") data = await make(`${await installedName()} will be deleted`, () => core.uninstall(id));
    else if (action === "cancel") await core.cancel(String(key));
    else if (action === "restart") await callPlugin("RestartGame");
    else if (action !== "ping") throw new Error("Unknown action: " + action);
    await reply({ state: "done", data });
  } catch (e) {
    await reply({ state: "failed", message: e.message });
  }
}

// ---- Windows and game ----

async function showWindow() {
  const { window: win } = await ow(overwolf.windows.obtainDeclaredWindow, "desktop");
  await ow(overwolf.windows.restore, win.id);
}

async function onGame(info) {
  const running = !!info && info.isRunning && info.classId === GAME_CLASS_ID;
  if (running === gameRunning) return;
  gameRunning = running;
  if (!running && gameDir) apply(true).catch(console.error);
  // The running game tells where it is, also for Epic and Game Pass.
  if (running && info.executionPath)
    try { setGame(await callPlugin("ResolveGame", info.executionPath)); } catch (e) { console.warn(e); }
  if (running && gameDir) checkUpdates().catch(console.warn);
  changed();
}

async function start() {
  try {
    plugin = (await ow(overwolf.extensions.current.getExtraObject, "sn2-mod-plugin")).object;
  } catch (e) {
    console.error("Plugin did not load", e);
  }
  overwolf.extensions.onAppLaunchTriggered.addListener(() => showWindow().catch(console.error));
  overwolf.notifications.onToastInteraction.addListener(e => {
    if (e.eventType !== "dismiss" && e.eventType !== "error") showWindow().catch(console.error);
  });
  overwolf.games.onGameInfoUpdated.addListener(e => onGame(e.gameInfo));
  await onGame((await ow(overwolf.games.getRunningGameInfo2)).gameInfo);
  setInterval(answerRequest, 1000);

  if (gameDir && plugin && !gameRunning) apply().catch(console.error); // left from last time
  if (!gameDir && plugin) {
    const found = await callPlugin("FindGame").catch(console.warn);
    if (found) setGame(found);
  }
  if (gameDir) checkUpdates().catch(console.warn); // offline is fine
  if (!gameRunning) await showWindow();
}
start().catch(console.error);

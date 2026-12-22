// Runs as long as the app does. Holds all logic; app.js only draws it and calls window.core.
const GAME_CLASS_ID = 27936; // Subnautica 2 in Overwolf's game list
const API = "https://api.curseforge.com";
const REQUIRED_DEPENDENCY = 3; // CurseForge FileRelationType
const POPULARITY = 2; // CurseForge ModsSearchSortField

let plugin;
let gameDir = localStorage.getItem("gameDir");
let gameRunning = false;
let polling = false;
let question = null; // { modName, answer(yes) } while a mod's install request waits for the player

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
  changed();
}

// Tells the open windows to redraw.
function changed() {
  window.dispatchEvent(new Event("changed"));
}

// ---- CurseForge ----

async function curseForge(path, body) {
  const key = typeof CURSEFORGE_API_KEY === "string" ? CURSEFORGE_API_KEY : "";
  if (!key) throw new Error("No CurseForge API key. Add it to windows/config.js.");
  const response = await fetch(API + path, {
    method: body ? "POST" : "GET",
    headers: { "x-api-key": key, Accept: "application/json", ...(body && { "Content-Type": "application/json" }) },
    body: body && JSON.stringify(body),
  });
  if (!response.ok) throw new Error(`CurseForge answered with error ${response.status}.`);
  return response.json();
}

async function curseForgeGameId() {
  const saved = Number(localStorage.getItem("curseForgeGameId"));
  if (saved) return saved;
  for (let index = 0, total = 1; index < total; index += 50) {
    const { data, pagination } = await curseForge(`/v1/games?index=${index}&pageSize=50`);
    const game = data.find(g => g.name.toLowerCase() === "subnautica 2");
    if (game) {
      localStorage.setItem("curseForgeGameId", game.id);
      return game.id;
    }
    total = pagination.totalCount;
  }
  throw new Error("This API key has no access to Subnautica 2 on CurseForge.");
}

async function getMod(modId) {
  const { data: mod } = await curseForge(`/v1/mods/${modId}`);
  if (mod.gameId !== await curseForgeGameId()) throw new Error("This mod is not for Subnautica 2.");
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
  const installed = await callPlugin("ListMods", game);
  for (const dependency of file.dependencies || [])
    if (dependency.relationType === REQUIRED_DEPENDENCY && !installed.some(m => m.modId === dependency.modId))
      await installMod(dependency.modId, 0, seen);
  await callPlugin("Install", game, file.downloadUrl, modId, file.id, mod.name);
}

// ---- Used by the windows ----

const core = {
  state: () => ({ gameDir, gameRunning }),
  question: () => question,
  installed: () => callPlugin("ListMods", requireGame()),
  install: async (modId, fileId = 0) => {
    // Also after a failure: a dependency may already be installed.
    try { await installMod(modId, fileId); } finally { changed(); }
  },
  setEnabled: async (id, enabled) => { await callPlugin("SetEnabled", requireGame(), id, enabled); changed(); },
  uninstall: async id => { await callPlugin("Uninstall", requireGame(), id); changed(); },
  configs: () => callPlugin("ListConfigs"),
  saveConfig: (mod, values) => callPlugin("SaveConfig", mod, JSON.stringify(values)),

  // The installed mods that have a newer file on CurseForge: { modId: fileId }.
  updates: async mods => {
    const modIds = mods.filter(m => m.modId).map(m => m.modId);
    if (!modIds.length) return {};
    const { data } = await curseForge("/v1/mods", { modIds });
    const current = Object.fromEntries(mods.map(m => [m.modId, m.fileId]));
    return Object.fromEntries(data.filter(m => m.mainFileId > current[m.id]).map(m => [m.id, m.mainFileId]));
  },
  search: async (text, index) => {
    const query = new URLSearchParams({
      gameId: String(await curseForgeGameId()), searchFilter: text, index: String(index), pageSize: "20",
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

// ---- Requests from the API mod (docs/PROTOCOL.md) ----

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

// Any mod can write a request, so the player decides. No answer within a minute counts as no.
async function playerAllows(modName) {
  let timer;
  try {
    return await new Promise((resolve, reject) => {
      question = { modName, answer: resolve };
      timer = setTimeout(() => resolve(false), 60000);
      changed();
      showWindow("in_game").catch(reject);
    });
  } finally {
    clearTimeout(timer);
    question = null;
    changed();
  }
}

async function handleRequest({ requestId, action, modId, fileId }) {
  const reply = status => callPlugin("WriteStatus", JSON.stringify({ protocol: 1, requestId, ...status }));
  try {
    let data = null;
    if (action === "list") data = await core.installed();
    else if (action === "install") {
      if (!Number.isInteger(modId) || modId <= 0) throw new Error("modId is missing.");
      await reply({ state: "asking" });
      if (!await playerAllows((await getMod(modId)).name)) return await reply({ state: "declined" });
      await reply({ state: "working" });
      await core.install(modId, Number.isInteger(fileId) ? fileId : 0);
    } else if (action === "restart") {
      await reply({ state: "working" });
      await callPlugin("RestartGame");
    } else if (action !== "ping") throw new Error("Unknown action: " + action);
    await reply({ state: "done", data });
  } catch (e) {
    await reply({ state: "failed", message: e.message });
  }
}

// ---- Windows and game ----

async function showWindow(name) {
  const { window: win } = await ow(overwolf.windows.obtainDeclaredWindow, name);
  await ow(overwolf.windows.restore, win.id);
}

async function toggleWindow() {
  const { window: win } = await ow(overwolf.windows.obtainDeclaredWindow, "in_game");
  await ow(win.isVisible ? overwolf.windows.hide : overwolf.windows.restore, win.id);
}

async function onGame(info) {
  const running = !!info && info.isRunning && info.classId === GAME_CLASS_ID;
  if (running === gameRunning) return;
  gameRunning = running;
  // The running game tells where it is, also for Epic and Game Pass.
  if (running && info.executionPath)
    try { setGame(await callPlugin("ResolveGame", info.executionPath)); } catch (e) { console.warn(e); }
  changed();
}

async function start() {
  try {
    plugin = (await ow(overwolf.extensions.current.getExtraObject, "sn2-mod-plugin")).object;
  } catch (e) {
    console.error("Plugin did not load", e);
  }
  overwolf.settings.hotkeys.onPressed.addListener(e => {
    if (e.name === "toggle_app" && gameRunning) toggleWindow().catch(console.error);
  });
  overwolf.extensions.onAppLaunchTriggered.addListener(() => {
    if (!gameRunning) showWindow("desktop").catch(console.error);
  });
  overwolf.games.onGameInfoUpdated.addListener(e => onGame(e.gameInfo));
  await onGame((await ow(overwolf.games.getRunningGameInfo2)).gameInfo);
  setInterval(answerRequest, 1000);

  if (!gameDir && plugin) {
    const found = await callPlugin("FindGame").catch(console.warn);
    if (found) setGame(found);
  }
  if (!gameRunning) await showWindow("desktop");
}
start().catch(console.error);

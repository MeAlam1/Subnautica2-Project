// Cloudflare Worker between the app / in-game menu and CurseForge, so the API key never ships.
const API = "https://api.curseforge.com";
const GAME_ID = "99704"; // Subnautica 2 on CurseForge
const ALLOWED = {
  GET: /^\/v1\/(categories|mods\/search|mods\/\d+(\/description|\/files(\/\d+)?)?)$/,
  POST: /^\/v1\/mods$/,
};
// The app calls from its own Overwolf origin, so the browser asks for these.
const CORS = { "Access-Control-Allow-Origin": "*", "Access-Control-Allow-Headers": "Content-Type, Accept" };

const fail = (status, errorMessage) => Response.json({ errorCode: status, errorMessage }, { status, headers: CORS });

export default {
  async fetch(request, env) {
    if (request.method === "OPTIONS") return new Response(null, { headers: CORS });
    const url = new URL(request.url);
    if (!ALLOWED[request.method]?.test(url.pathname)) return fail(404, "Not available.");
    const { success } = await env.LIMITER.limit({ key: request.headers.get("CF-Connecting-IP") || "" });
    if (!success) return fail(429, "Too many requests. Wait a minute and try again.");

    if (/^\/v1\/(categories|mods\/search)$/.test(url.pathname)) url.searchParams.set("gameId", GAME_ID);
    const post = request.method === "POST";
    const response = await fetch(API + url.pathname + url.search, {
      method: request.method,
      headers: { "x-api-key": env.CURSEFORGE_API_KEY, Accept: "application/json", ...(post && { "Content-Type": "application/json" }) },
      body: post ? await request.text() : undefined,
    });
    return new Response(response.body, {
      status: response.status,
      headers: { ...CORS, "Content-Type": response.headers.get("Content-Type") || "application/json" },
    });
  },
};

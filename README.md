# SN2 Mod Manager (Overwolf app)

Desktop app that installs, updates, turns off, deletes and configures Subnautica 2 mods. Also mod sets, and starting the game once without mods.
It shows nothing in the game itself: that is the job of the SN2 Mods Menu mod (`ModMenuSN2`), which the app can add.
Each works without the other. They talk through files: see [docs/PROTOCOL.md](docs/PROTOCOL.md).

## Layout

- `manifest.json` - Overwolf manifest (game 27936)
- `windows/background.js` - all logic: CurseForge, game detection, requests from the in-game menu
- `windows/app.*` - the desktop window
- `plugin/ModPlugin.cs` - file work JavaScript can't do; `plugin/Test.cs` is its self-check
- `proxy/` - Cloudflare Worker that passes CurseForge calls on and adds the API key
## Build

1. The CurseForge API key lives only in the Cloudflare Worker in `proxy/`. After changing the worker: `node proxy/test.mjs`, then `npx wrangler@4.172.1 deploy` in `proxy`. New key: `npx wrangler@4.172.1 secret put CURSEFORGE_API_KEY`.
2. Package the `ModMenuSN2` Unreal plugin to `..\Packaged\Mods`. The build puts a copy in the app, so repeat both steps when the menu changes.
3. Run `.\build.ps1`. Needs PowerShell 7 and Node; the C# compiler comes with Windows.

## Run in Overwolf

Needs an Overwolf account that is whitelisted as developer. Load this folder as an unpacked extension after building.
Overwolf shows notifications only for the packed app (`dist\SN2ModManager.opk`).

## Where mods go

| Type | Enabled | Disabled |
|---|---|---|
| Plugin mod | `Subnautica2\Mods` | `Subnautica2\ModsDisabled\plugins` |
| Pak mod | `Subnautica2\Content\Paks\~mods` | `Subnautica2\ModsDisabled\paks` |
| Blueprint mod | `Subnautica2\Content\Paks\LogicMods` | `Subnautica2\ModsDisabled\blueprints` |

UE4SS mods are listed but not changed.

Changes made while the game runs wait in `Subnautica2\ModsDisabled\.waiting` until it closes.
"Start without mods" turns every mod off and puts "turn on again" in that same waiting list, so they come back even if the app closes.
Deleted mods stay in `Subnautica2\ModsDisabled\.deleted` for 30 days.

# SN2 Mod Manager (Overwolf app)

In-game and desktop app that installs, updates, disables, deletes and configures Subnautica 2 mods.
Works without the API mod, and the API mod works without this app. They talk through files: see [docs/PROTOCOL.md](docs/PROTOCOL.md).

## Layout

- `manifest.json` - Overwolf manifest (game 27936, hotkey Ctrl+Shift+M)
- `windows/background.js` - all logic: CurseForge, game detection, requests from the API mod
- `windows/app.*` - the UI, shared by the desktop and the in-game window
- `plugin/ModPlugin.cs` - file work JavaScript can't do; `plugin/Test.cs` is its self-check

## Build

1. Copy `windows/config.example.js` to `windows/config.js` and paste your CurseForge API key.
2. Run `.\build.ps1`. Needs PowerShell 7 and Node; the C# compiler comes with Windows.

## Run in Overwolf

Needs an Overwolf account that is whitelisted as developer. Load this folder as an unpacked extension after building.

## Where mods go

| Type | Enabled | Disabled |
|---|---|---|
| Plugin mod | `Subnautica2\Mods` | `Subnautica2\ModsDisabled\plugins` |
| Pak mod | `Subnautica2\Content\Paks\~mods` | `Subnautica2\ModsDisabled\paks` |
| Blueprint mod | `Subnautica2\Content\Paks\LogicMods` | `Subnautica2\ModsDisabled\blueprints` |

UE4SS mods are listed but not changed.

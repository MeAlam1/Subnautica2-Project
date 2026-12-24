# App <-> in-game menu mod protocol (version 1)

Both sides only exchange JSON files in one folder. Neither needs the other: when one is missing, nobody reads its files.

Folder: `<ProjectSavedDir>/SN2ModAPI/`, on Steam `%LOCALAPPDATA%\Subnautica2\Saved\SN2ModAPI\`.
It is outside the mod's own folder, so updating or deleting the menu mod keeps everyone's settings.

| File | Written by | Purpose |
|---|---|---|
| `configs/<ModName>.json` | mod | Which settings a mod has |
| `values/<ModName>.json` | app, or the mod's own menu | What the player chose |
| `installed.json` | app | Installed mods and waiting changes |
| `request.json` | mod | One request to the app |
| `status.json` | app | The answer |

`<ModName>` must be a valid Windows file name. Use the plugin name.

## Configs

`configs/SwimMod.json`, written by the mod the settings belong to, when it starts:

```json
{
  "title": "Swim Mod",
  "entries": [
    { "key": "speed", "type": "number", "label": "Swim speed", "description": "1 is normal", "default": 1, "min": 0, "max": 5, "step": 0.1 },
    { "key": "glow",  "type": "bool",   "label": "Glow",  "default": true },
    { "key": "color", "type": "choice", "label": "Color", "options": ["blue", "red"], "default": "blue" },
    { "key": "tag",   "type": "text",   "label": "Name tag", "default": "" }
  ]
}
```

`description`, `min`, `max` and `step` are optional. The app writes `values/SwimMod.json`:

```json
{ "speed": 2.5, "glow": true, "color": "red", "tag": "" }
```

The mod uses the default for a missing key and must check values itself: players can edit the file.
Re-read the file (for example every second, or when the pause menu closes) to apply changes while playing.

## Installed mods

The app rewrites `installed.json` when it starts, when the game starts and after every change it makes:

```json
{
  "protocol": 1,
  "updated": "2026-12-24T13:00:00Z",
  "mods": [{ "id": "plugins/SwimMod", "type": "plugins", "name": "Swim Mod", "version": "1.0", "enabled": true, "modId": 123, "fileId": 456, "updateFileId": 0, "readOnly": false }],
  "waiting": [{ "key": "install/789", "action": "install", "name": "Other Mod", "modId": 789, "fileId": 1011, "error": "" }]
}
```

`type` is `plugins`, `paks`, `blueprints` or `ue4ss`. `modId` 0 means it is not known. `updateFileId` is the newer file on CurseForge, or 0. `readOnly` mods can't be changed.
The file stays behind when the app is closed or removed: `ping` first before offering buttons that need the app.

## Changes wait for the game to close

The game locks mod files and only loads mods at its start. So every change is prepared at once (downloads included) and carried out
when the game closes. Until then it is in `waiting`. `action` is `install`, `enable`, `disable` or `delete`.
For everything except `install`, `key` is the mod's `id`. A new change replaces a waiting one with the same `key`.
A change that failed keeps waiting with the reason in `error`, and is tried again the next time.

## Requests

The mod writes `request.json`. The app picks it up within about a second, deletes it and answers in `status.json`.
Send one request at a time. Requests older than 30 seconds are dropped.

```json
{ "requestId": "unique text", "action": "install", "modId": 123, "fileId": 456 }
```

| action | Does |
|---|---|
| `ping` | Nothing. An answer means the app is running. |
| `list` | `data` is the list of installed mods. |
| `install` | Installs or updates a CurseForge mod and its missing required dependencies. Without `fileId`: the main file. |
| `setEnabled` | Turns on or off the installed mod `id`. Needs `enabled`: true or false. |
| `delete` | Deletes the installed mod `id`. The player can restore it in the app for 30 days. |
| `cancel` | Drops the waiting change with this `key`. |
| `restart` | Waits up to a minute for the game to close, carries out the waiting changes, then starts it again. Steam version only. The mod quits the game after `working`. |

`modId` and `fileId` are numbers, not text.

```json
{ "protocol": 1, "requestId": "unique text", "state": "working | done | failed", "data": null, "message": "only when failed" }
```

`install`, `setEnabled` and `delete` answer `done` with `"data": { "waiting": true }` when the change waits for the game to close.
The app doesn't ask the player, so ask in your menu before deleting. It shows a Windows notification for each change, and all of them can be undone in the app.
Ignore a `status.json` with another `requestId`. No answer to `ping` after 5 seconds means the app is not running.

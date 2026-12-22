# App <-> API mod protocol (version 1)

Both sides only exchange JSON files in one folder. Neither needs the other: when one is missing, nobody reads its files.

Folder: `<ProjectSavedDir>/SN2ModAPI/`, on Steam `%LOCALAPPDATA%\Subnautica2\Saved\SN2ModAPI\`.
It is outside the mod's own folder, so updating or deleting the API mod keeps everyone's settings.

| File | Written by | Purpose |
|---|---|---|
| `configs/<ModName>.json` | mod | Which settings a mod has |
| `values/<ModName>.json` | app, or the mod's own menu | What the player chose |
| `request.json` | mod | One request to the app |
| `status.json` | app | The answer |

`<ModName>` must be a valid Windows file name. Use the plugin name.

## Configs

`configs/SwimMod.json`, written by the API mod when a mod registers its settings:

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
| `install` | Asks the player, then installs or updates a CurseForge mod and its missing required dependencies. Without `fileId`: the main file. |
| `restart` | Waits up to a minute for the game to close, then starts it again. The mod quits the game after `working`. |

`modId` and `fileId` are numbers, not text. Deleting is on purpose not available to mods, only to the player in the app.

```json
{ "protocol": 1, "requestId": "unique text", "state": "asking | working | done | declined | failed", "data": null, "message": "only when failed" }
```

`install` answers `asking` first and opens the app in the game. Without an answer from the player within a minute it becomes `declined`.
Ignore a `status.json` with another `requestId`. No answer to `ping` after 5 seconds means the app is not running.

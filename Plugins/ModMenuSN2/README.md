# SN2 Mods Menu

A "Mods" screen inside Subnautica 2, built from the game's own UI. Opens from the main menu, the pause menu or with F6.

| Tab | Without the SN2 Mods Manager app | With the app running |
|---|---|---|
| Browse | Search CurseForge, open a mod's page there | Install and update |
| Installed | Shows the active plugin mods | Update, turn on/off, delete, cancel, restart and apply |
| Settings | Works | Works |

Talks to the app through the files described in the app's `docs/PROTOCOL.md`. Contains no exe.

## Add settings to your own mod

Write `<ProjectSavedDir>/SN2ModAPI/configs/<YourPluginName>.json` when your mod starts (Blueprint: Load Json from String, Save Json to File).
Read `values/<YourPluginName>.json` next to it for what the player chose. Format: `docs/PROTOCOL.md`, "Configs".
No dependency on this mod is needed: without it, your mod just uses its defaults.

## Where things are

- `ModActor`: adds the Mods button (main menu and pause menu) and handles F6
- `Core/BP_MM_App`: all contact with the app (`Send`, `Poll`, `Load`)
- `Core/BP_MM_Manager`: CurseForge data, install button text (`LabelFor`)
- `Core/BP_MM_Config`: address of the CurseForge proxy (`SN2ModManagerApp/proxy`), which adds the API key. Never put the real key here; `CurseForgeApiKey` only has to be non-empty.
- `UI/WBP_MM_Root`: tabs and popups. `UI/WBP_MM_Installed`, `UI/WBP_MM_Settings`: the other tabs

Timers stand still while the game is paused, so polling and the button search run from Tick.

## Do not run together with the old ModManager

Both replace the game instance and add a menu button. Turn the old one off first.

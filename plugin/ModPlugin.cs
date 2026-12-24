// Everything the app needs that JavaScript in Overwolf can't do: unzip, move and delete mod files.
// Overwolf exposes the public methods to JS. Every callback gets one JSON string:
//   {"ok":true,"data":...}  or  {"ok":false,"message":"..."}
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace SN2
{
    public class ModPlugin
    {
        const string SteamAppId = "1962700";
        const string GameProcess = "Subnautica2-Win64-Shipping";
        static readonly string[] GameProcesses = { GameProcess, "Subnautica2EOS-Win64-Shipping", "Subnautica2-WinGDK-Shipping" };
        internal static Func<bool> GameRunning = () => GameProcesses.Any(p => Process.GetProcessesByName(p).Length > 0);
        const int KeepDeletedDays = 30;
        const string RecordFile = "mm_install.json"; // same record the old SN2ModHelper wrote, so its installs are recognised
        static readonly string[] AllowedHosts = { "edge.forgecdn.net", "mediafilez.forgecdn.net" };
        static readonly string[] PakExtensions = { ".pak", ".ucas", ".utoc", ".sig" };
        static readonly object Gate = new object();

        // Mod type -> folder inside the game's Subnautica2 folder.
        static readonly Dictionary<string, string> Roots = new Dictionary<string, string> {
            { "plugins", "Mods" }, { "paks", @"Content\Paks\~mods" }, { "blueprints", @"Content\Paks\LogicMods" } };
        // Outside Mods and Content\Paks, because the engine searches both recursively.
        const string DisabledRoot = "ModsDisabled";

        // The API mod reaches this folder with Blueprint's ProjectSavedDir.
        internal static string BridgeDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Subnautica2\Saved\SN2ModAPI");

        // ---- Called from JS ----

        public void FindGame(Action<object> callback) { Run(callback, FindSteamGame); }
        public void ResolveGame(string path, Action<object> callback) { Run(callback, () => Game(path)); }
        public void ListMods(string game, Action<object> callback) { Run(callback, () => List(Game(game))); }
        public void Install(string game, string url, int modId, int fileId, string name, Action<object> callback)
        {
            // Not under the lock: the game must still get answers during a long download.
            Task.Run(() => callback(Envelope(() => { Download(Game(game), url, modId, fileId, name); return null; })));
        }
        public void SetEnabled(string game, string id, bool enabled, Action<object> callback)
        {
            Run(callback, () => { QueueToggle(Game(game), id, enabled); return null; });
        }
        public void Uninstall(string game, string id, Action<object> callback)
        {
            Run(callback, () => { QueueDelete(Game(game), id); return null; });
        }
        public void ListWaiting(string game, Action<object> callback) { Run(callback, () => Waiting(Game(game))); }
        public void Cancel(string game, string key, Action<object> callback)
        {
            Run(callback, () => { Unqueue(Game(game), key); return null; });
        }
        // With wait: gives a closing game up to a minute, because its files stay locked until it is gone.
        public void Apply(string game, bool wait, Action<object> callback)
        {
            Task.Run(() => callback(Envelope(() => {
                for (int i = 0; wait && i < 120 && GameRunning(); i++) Thread.Sleep(500);
                lock (Gate) return ApplyChanges(Game(game));
            })));
        }
        public void ListDeleted(string game, Action<object> callback) { Run(callback, () => Deleted(Game(game))); }
        public void Restore(string game, string key, Action<object> callback)
        {
            Run(callback, () => { RestoreDeleted(Game(game), key); return null; });
        }
        public void ReadRequest(Action<object> callback) { Run(callback, TakeRequest); }
        public void WriteStatus(string json, Action<object> callback)
        {
            Run(callback, () => { WriteAtomic(Path.Combine(BridgeDir, "status.json"), json); return null; });
        }
        public void Play(string game, bool withoutMods, Action<object> callback)
        {
            // Not under the lock: starting can take a while.
            Task.Run(() => callback(Envelope(() => { Launch(Game(game), withoutMods, 120000); return null; })));
        }
        // json: { modId: newest fileId }
        public void SetUpdates(string game, string json, Action<object> callback)
        {
            Run(callback, () => { newest = new JavaScriptSerializer().Deserialize<Dictionary<string, int>>(json); Publish(Game(game)); return null; });
        }
        public void InstallMenu(string game, Action<object> callback)
        {
            Run(callback, () => { QueueMenu(Game(game), Path.Combine(Path.GetDirectoryName(typeof(ModPlugin).Assembly.Location), MenuMod + ".zip")); return null; });
        }
        public void ListConfigs(Action<object> callback) { Run(callback, Configs); }
        public void SaveConfig(string mod, string json, Action<object> callback)
        {
            Run(callback, () => { WriteAtomic(Path.Combine(BridgeDir, "values", SafeName(mod) + ".json"), json); return null; });
        }
        public void RestartGame(Action<object> callback)
        {
            // Not under the lock: this waits up to a minute for the game to close.
            Task.Run(() => callback(Envelope(() => { Restart(); return null; })));
        }

        static void Run(Action<object> callback, Func<object> work)
        {
            Task.Run(() => callback(Envelope(() => { lock (Gate) return work(); })));
        }

        static string Envelope(Func<object> work)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            try { return json.Serialize(new { ok = true, data = work() }); }
            catch (Exception e) { return json.Serialize(new { ok = false, message = e.Message }); }
        }

        // ---- Finding the game ----

        // Accepts the install folder, the inner Subnautica2 folder or the game exe; returns the inner folder.
        internal static string Game(string path)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                string inner = Path.Combine(path, "Subnautica2");
                if (Directory.Exists(Path.Combine(inner, @"Content\Paks"))) return Path.GetFullPath(inner);
                for (string d = Path.GetFullPath(path); d != null; d = Path.GetDirectoryName(d))
                    if (Path.GetFileName(d).Equals("Subnautica2", StringComparison.OrdinalIgnoreCase)
                        && Directory.Exists(Path.Combine(d, @"Content\Paks"))) return d;
            }
            throw new Exception("This is not a Subnautica 2 folder: " + path);
        }

        // Null when Steam doesn't have the game. Epic and Game Pass: taken from the running game or picked by the user.
        static object FindSteamGame()
        {
            string steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            string vdf = steam == null ? null : Path.Combine(steam, @"steamapps\libraryfolders.vdf");
            if (vdf == null || !File.Exists(vdf)) return null;
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
            {
                string apps = Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps");
                string acf = Path.Combine(apps, "appmanifest_" + SteamAppId + ".acf");
                if (!File.Exists(acf)) continue;
                string dir = Regex.Match(File.ReadAllText(acf), "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value;
                try { return Game(Path.Combine(apps, "common", dir)); } catch { }
            }
            return null;
        }

        static void Restart()
        {
            Process[] running = Process.GetProcessesByName(GameProcess);
            if (running.Length == 0) throw new Exception("Subnautica 2 (Steam) is not running.");
            string exe = running[0].MainModule.FileName;
            foreach (Process p in running)
                if (!p.WaitForExit(60000)) throw new Exception("Subnautica 2 did not close.");
            string game = Game(exe);
            lock (Gate) ApplyChanges(game);
            string launcher = Path.Combine(Path.GetDirectoryName(game), "Subnautica2.exe");
            Process.Start(new ProcessStartInfo(launcher) { WorkingDirectory = Path.GetDirectoryName(launcher), UseShellExecute = true });
        }

        internal static Action<string> StartGame = game => {
            // Through Steam where possible: the exe would only ask Steam to start it again.
            bool steam = game.IndexOf(@"\steamapps\", StringComparison.OrdinalIgnoreCase) >= 0;
            string launcher = Path.Combine(Path.GetDirectoryName(game), "Subnautica2.exe");
            if (!steam && !File.Exists(launcher)) throw new Exception("Start this version of the game from its own launcher.");
            Process.Start(new ProcessStartInfo(steam ? "steam://rungameid/" + SteamAppId : launcher) { UseShellExecute = true });
        };
        static volatile bool starting; // the mods are off for a start without mods, but the game isn't there yet

        // Without mods: every mod waits to be turned on again, so that happens when the game closes, even after a crash of the app.
        internal static void Launch(string game, bool withoutMods, int timeout)
        {
            try
            {
                lock (Gate)
                {
                    if (starting || GameRunning()) throw new Exception("Subnautica 2 is already running.");
                    ApplyChanges(game);
                    if (withoutMods) { TurnOffUntilClosed(game); starting = true; }
                }
                StartGame(game);
                if (withoutMods && !SpinWait.SpinUntil(() => { Thread.Sleep(100); return GameRunning(); }, timeout))
                    throw new Exception("Subnautica 2 did not start, so your mods are turned on again.");
                starting = false;
            }
            catch
            {
                starting = false;
                lock (Gate) ApplyChanges(game);
                throw;
            }
        }

        static void TurnOffUntilClosed(string game)
        {
            if (Waiting(game).Count > 0) throw new Exception("Some changes are still waiting. Cancel them or try them again first.");
            var mods = List(game).Where(m => (bool)m["enabled"] && !(bool)m["readOnly"]).ToArray();
            foreach (var m in mods) Queue(game, "enable", (string)m["id"], (string)m["name"], (int)m["modId"], 0, "");
            foreach (var m in mods) Toggle(game, (string)m["id"], false);
        }

        // ---- Installed mods ----

        static Dictionary<string, int> newest = new Dictionary<string, int>(); // modId -> newest file on CurseForge

        internal static List<Dictionary<string, object>> List(string game)
        {
            var mods = new List<Dictionary<string, object>>();
            foreach (string type in Roots.Keys)
                foreach (bool enabled in new[] { true, false })
                {
                    string root = Root(game, type, enabled);
                    if (!Directory.Exists(root)) continue;
                    foreach (string dir in Directory.GetDirectories(root))
                    {
                        string uplugin = type == "plugins" ? Directory.GetFiles(dir, "*.uplugin").FirstOrDefault() : null;
                        bool isMod = type == "plugins" ? uplugin != null : Directory.GetFiles(dir, "*.pak", SearchOption.AllDirectories).Length > 0;
                        if (!isMod) continue;
                        var info = uplugin == null ? new Dictionary<string, object>() : ReadJson(uplugin);
                        var record = ReadJson(Path.Combine(dir, RecordFile));
                        string name = Text(info, "FriendlyName");
                        if (name == "") name = Text(record, "name");
                        mods.Add(Mod(type, Path.GetFileName(dir), name, Text(info, "VersionName"), enabled, record));
                    }
                    if (type != "plugins")
                        foreach (string pak in Directory.GetFiles(root, "*.pak"))
                            mods.Add(Mod(type, Path.GetFileName(pak), Path.GetFileNameWithoutExtension(pak), "", enabled, null));
                }
            mods.AddRange(Ue4ss(game));
            return mods.OrderBy(m => (string)m["name"], StringComparer.OrdinalIgnoreCase).ToList();
        }

        static Dictionary<string, object> Mod(string type, string file, string name, string version, bool enabled, Dictionary<string, object> record)
        {
            int modId = 0, fileId = 0;
            if (record != null) { int.TryParse(Text(record, "modId"), out modId); int.TryParse(Text(record, "fileId"), out fileId); }
            int update;
            if (modId == 0 || !newest.TryGetValue(modId.ToString(CultureInfo.InvariantCulture), out update) || update <= fileId) update = 0;
            return new Dictionary<string, object> {
                { "id", type + "/" + file }, { "type", type }, { "name", name == "" ? file : name }, { "version", version },
                { "enabled", enabled }, { "modId", modId }, { "fileId", fileId }, { "updateFileId", update }, { "readOnly", type == "ue4ss" } };
        }

        // UE4SS mods are only shown: UE4SS has its own switches (enabled.txt, mods.txt).
        static readonly string[] Ue4ssBuiltIn = { "shared", "BPModLoaderMod", "BPML_GenericFunctions", "CheatManagerEnablerMod", "ConsoleCommandsMod",
            "ConsoleEnablerMod", "Keybinds", "LineTraceMod", "SplitScreenMod", "jsbLuaProfilerMod", "ActorDumperMod" };
        static IEnumerable<Dictionary<string, object>> Ue4ss(string game)
        {
            foreach (string root in new[] { @"Binaries\Win64\ue4ss\Mods", @"Binaries\Win64\Mods" }.Select(r => Path.Combine(game, r)).Where(Directory.Exists))
            {
                string modsTxt = Path.Combine(root, "mods.txt");
                string[] on = File.Exists(modsTxt)
                    ? File.ReadAllLines(modsTxt).Select(l => l.Split(':')).Where(p => p.Length == 2 && p[1].Trim() == "1").Select(p => p[0].Trim()).ToArray()
                    : new string[0];
                foreach (string dir in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(dir);
                    if (Ue4ssBuiltIn.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    bool enabled = on.Contains(name, StringComparer.OrdinalIgnoreCase) || File.Exists(Path.Combine(dir, "enabled.txt"));
                    yield return Mod("ue4ss", name, name, "", enabled, null);
                }
            }
        }

        internal static void Toggle(string game, string id, bool enabled)
        {
            string type, file;
            Parse(id, out type, out file);
            Move(Root(game, type, !enabled), Root(game, type, enabled), file);
        }

        internal static void Remove(string game, string id)
        {
            string type, file;
            Parse(id, out type, out file);
            string root = new[] { true, false }.Select(e => Root(game, type, e)).FirstOrDefault(r => Exists(Path.Combine(r, file)));
            if (root == null) throw new Exception("This mod is no longer installed.");
            var mod = Find(game, id);
            string dir = Path.Combine(DeletedDir(game), DateTime.UtcNow.ToString(DeletedStamp, CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
            WriteAtomic(Path.Combine(dir, DeletedFile), new JavaScriptSerializer().Serialize(new {
                id, name = mod == null ? file : mod["name"], enabled = root == Root(game, type, true) }));
            try { Move(root, dir, file); }
            catch
            {
                // Not recursive, so this can never take mod files with it.
                try { File.Delete(Path.Combine(dir, DeletedFile)); Directory.Delete(dir); } catch { }
                throw;
            }
        }

        // ---- Deleted mods, kept for a while so a mistake can be undone ----

        const string DeletedFile = "deleted.json", DeletedStamp = "yyyyMMddHHmmss";
        static string DeletedDir(string game) { return Path.Combine(game, DisabledRoot, ".deleted"); }

        static IEnumerable<string> DeletedDirs(string game)
        {
            string root = DeletedDir(game);
            return Directory.Exists(root) ? Directory.GetDirectories(root).OrderByDescending(d => d) : Enumerable.Empty<string>();
        }

        internal static List<Dictionary<string, object>> Deleted(string game)
        {
            return DeletedDirs(game).Where(d => File.Exists(Path.Combine(d, DeletedFile))).Select(d => {
                var info = ReadJson(Path.Combine(d, DeletedFile));
                return new Dictionary<string, object> { { "key", Path.GetFileName(d) }, { "name", Text(info, "name") } };
            }).ToList();
        }

        internal static void RestoreDeleted(string game, string key)
        {
            string dir = Path.Combine(DeletedDir(game), SafeName(key));
            var info = ReadJson(Path.Combine(dir, DeletedFile));
            string id = Text(info, "id"), type, file;
            Parse(id, out type, out file);
            if (Find(game, id) != null) throw new Exception("This mod is installed again already. Delete that copy first.");
            Move(dir, Root(game, type, Text(info, "enabled") == "True"), file);
            try { File.Delete(Path.Combine(dir, DeletedFile)); Directory.Delete(dir); } catch { }
            Publish(game);
        }

        static void CleanUp(string game)
        {
            foreach (string dir in DeletedDirs(game))
            {
                DateTime deleted;
                if (DateTime.TryParseExact(Path.GetFileName(dir).Split('-')[0], DeletedStamp, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out deleted)
                    && deleted < DateTime.UtcNow.AddDays(-KeepDeletedDays))
                    try { Directory.Delete(dir, true); } catch { }
            }
            // Downloads left behind when the app was closed halfway. A day old, so never one that is still busy.
            if (!Directory.Exists(WaitingDir(game))) return;
            string[] used = Waiting(game).Select(c => Text(c, "zip")).ToArray();
            foreach (string zip in Directory.GetFiles(WaitingDir(game), "*.zip"))
                if (!used.Contains(Path.GetFileName(zip)) && File.GetLastWriteTimeUtc(zip) < DateTime.UtcNow.AddDays(-1))
                    try { File.Delete(zip); } catch { }
        }

        // ---- Changes that wait until the game is closed ----
        // Every change goes through here. They are saved on disk, so they survive closing the app.

        static string WaitingDir(string game) { return Path.Combine(game, DisabledRoot, ".waiting"); }
        static string WaitingFile(string game) { return Path.Combine(WaitingDir(game), "changes.json"); }

        internal static List<Dictionary<string, object>> Waiting(string game)
        {
            if (!File.Exists(WaitingFile(game))) return new List<Dictionary<string, object>>();
            return new JavaScriptSerializer().Deserialize<List<Dictionary<string, object>>>(File.ReadAllText(WaitingFile(game)));
        }

        static void SaveWaiting(string game, List<Dictionary<string, object>> changes)
        {
            WriteAtomic(WaitingFile(game), new JavaScriptSerializer().Serialize(changes));
        }

        // A new change replaces the one that was waiting for the same mod.
        static void Queue(string game, string action, string key, string name, int modId, int fileId, string zip)
        {
            Unqueue(game, key);
            var changes = Waiting(game);
            changes.Add(new Dictionary<string, object> { { "key", key }, { "action", action }, { "name", name },
                { "modId", modId }, { "fileId", fileId }, { "zip", zip }, { "error", "" } });
            SaveWaiting(game, changes);
            Publish(game);
        }

        internal static void Unqueue(string game, string key)
        {
            var changes = Waiting(game);
            var change = changes.FirstOrDefault(c => Text(c, "key") == key);
            if (change == null) return;
            changes.Remove(change);
            SaveWaiting(game, changes);
            DeleteZip(game, change);
            Publish(game);
        }

        static void DeleteZip(string game, Dictionary<string, object> change)
        {
            string zip = Text(change, "zip");
            if (zip != "") try { File.Delete(Path.Combine(WaitingDir(game), SafeName(zip))); } catch { }
        }

        static Dictionary<string, object> Find(string game, string id)
        {
            return List(game).FirstOrDefault(m => ((string)m["id"]).Equals(id, StringComparison.OrdinalIgnoreCase));
        }

        static Dictionary<string, object> Changeable(string game, string id)
        {
            string type, file;
            Parse(id, out type, out file);
            var mod = Find(game, id);
            if (mod == null) throw new Exception("This mod is no longer installed.");
            return mod;
        }

        internal static void QueueToggle(string game, string id, bool enabled)
        {
            var mod = Changeable(game, id);
            if ((bool)mod["enabled"] == enabled) Unqueue(game, (string)mod["id"]); // back to how it already is
            else Queue(game, enabled ? "enable" : "disable", (string)mod["id"], (string)mod["name"], (int)mod["modId"], 0, "");
        }

        internal static void QueueDelete(string game, string id)
        {
            var mod = Changeable(game, id);
            Queue(game, "delete", (string)mod["id"], (string)mod["name"], (int)mod["modId"], 0, "");
        }

        internal static void QueueInstall(string game, string zip, int modId, int fileId, string name)
        {
            Queue(game, "install", "install/" + modId, name, modId, fileId, Path.GetFileName(zip));
        }

        // The in-game menu comes with the app.
        // shortcut: no update check for it, give it a real mod id once it is on CurseForge
        const string MenuMod = "ModMenuSN2", OldMenuMod = "plugins/ModManager";
        internal static void QueueMenu(string game, string source)
        {
            if (!File.Exists(source)) throw new Exception("This copy of the app does not contain the in-game menu.");
            Directory.CreateDirectory(WaitingDir(game));
            string zip = Path.Combine(WaitingDir(game), Guid.NewGuid().ToString("N") + ".zip");
            File.Copy(source, zip);
            QueueInstall(game, zip, 0, 0, "SN2 Mods Menu");
            // Both change the same menus, so only one can be on.
            if (Find(game, OldMenuMod) != null) QueueToggle(game, OldMenuMod, false);
        }

        internal static Dictionary<string, object> ApplyChanges(string game)
        {
            bool running = starting || GameRunning();
            if (!running)
            {
                var changes = Waiting(game);
                foreach (var change in changes.ToArray())
                {
                    try
                    {
                        ApplyChange(game, change);
                        changes.Remove(change);
                    }
                    catch (Exception e) { change["error"] = e.Message; } // stays waiting: tried again next time
                    SaveWaiting(game, changes);
                    if (!changes.Contains(change)) DeleteZip(game, change);
                }
                CleanUp(game);
            }
            Publish(game);
            return new Dictionary<string, object> { { "running", running }, { "waiting", Waiting(game) } };
        }

        static void ApplyChange(string game, Dictionary<string, object> change)
        {
            string action = Text(change, "action"), key = Text(change, "key");
            if (action == "install")
            {
                string zip = Path.Combine(WaitingDir(game), SafeName(Text(change, "zip")));
                WithStaging(game, staging => InstallZip(game, zip, staging, (int)change["modId"], (int)change["fileId"], Text(change, "name")));
                return;
            }
            var mod = Find(game, key);
            if (mod == null) return; // the player removed it by hand
            if (action == "delete") Remove(game, key);
            else if ((bool)mod["enabled"] != (action == "enable")) Toggle(game, key, action == "enable");
        }

        // What the mod menu in the game reads, because Blueprint can't look into folders.
        static void Publish(string game)
        {
            string json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(new {
                protocol = 1, updated = DateTime.UtcNow.ToString("s", CultureInfo.InvariantCulture) + "Z", mods = List(game), waiting = Waiting(game) });
            // The change itself worked, so a busy file here must not report it as failed.
            try { WriteAtomic(Path.Combine(BridgeDir, "installed.json"), json); } catch (IOException) { }
        }

        static void Parse(string id, out string type, out string file)
        {
            string[] parts = (id ?? "").Split('/');
            if (parts.Length != 2 || !Roots.ContainsKey(parts[0])) throw new Exception("Unknown mod: " + id);
            type = parts[0];
            file = SafeName(parts[1]);
        }

        static string Root(string game, string type, bool enabled)
        {
            return enabled ? Path.Combine(game, Roots[type]) : Path.Combine(game, DisabledRoot, type);
        }

        // Moves a mod folder, or a loose pak together with its .ucas/.utoc/.sig.
        static void Move(string fromRoot, string toRoot, string file)
        {
            string from = Path.Combine(fromRoot, file), to = Path.Combine(toRoot, file);
            if (!Exists(from)) throw new Exception("This mod is no longer in " + fromRoot);
            if (Exists(to)) throw new Exception("Another copy of this mod is already in " + toRoot);
            Directory.CreateDirectory(toRoot);
            var moved = new List<string[]>();
            try
            {
                if (Directory.Exists(from)) { Directory.Move(from, to); return; }
                foreach (string ext in PakExtensions)
                {
                    string source = Path.ChangeExtension(from, ext), target = Path.ChangeExtension(to, ext);
                    if (!File.Exists(source)) continue;
                    File.Move(source, target);
                    moved.Add(new[] { source, target });
                }
            }
            catch (Exception e)
            {
                foreach (string[] m in moved) File.Move(m[1], m[0]);
                if (e is IOException || e is UnauthorizedAccessException)
                    throw new Exception("Can't move " + file + ". If Subnautica 2 is running, close it and try again. (" + e.Message + ")");
                throw;
            }
        }

        // ---- Installing ----

        static void Download(string game, string url, int modId, int fileId, string name)
        {
            Uri uri;
            if (!Uri.TryCreate((url ?? "").Replace(" ", "%20"), UriKind.Absolute, out uri) || uri.Scheme != "https"
                || !AllowedHosts.Contains(uri.Host.ToLowerInvariant()) || !uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new Exception("Only .zip files from CurseForge can be installed.");
            Directory.CreateDirectory(WaitingDir(game));
            string zip = Path.Combine(WaitingDir(game), Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var web = new WebClient()) web.DownloadFile(uri, zip);
                // Now, not after the restart, so the player hears it while choosing.
                using (ZipArchive archive = ZipFile.OpenRead(zip)) RequireSupported(archive.Entries.Select(e => e.FullName), name);
                lock (Gate) QueueInstall(game, zip, modId, fileId, name);
            }
            catch
            {
                try { File.Delete(zip); } catch { }
                throw;
            }
        }

        static void RequireSupported(IEnumerable<string> files, string name)
        {
            string[] paths = files.Select(f => "/" + f.Replace('\\', '/')).ToArray();
            if (paths.Any(f => f.EndsWith(".uplugin", StringComparison.OrdinalIgnoreCase))) return;
            if (paths.Any(f => PakExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()) && f.IndexOf("/LogicMods/", StringComparison.OrdinalIgnoreCase) >= 0)
                || !paths.Any(f => f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)))
                throw new Exception(name + " is not a plugin or pak mod (probably a UE4SS mod). Install it with the CurseForge app.");
        }

        internal static void InstallZip(string game, string zip, string staging, int modId, int fileId, string name)
        {
            string unpacked = Path.Combine(staging, "x");
            Extract(zip, unpacked);
            RequireSupported(Directory.GetFiles(unpacked, "*", SearchOption.AllDirectories).Select(f => f.Substring(unpacked.Length)), name);
            string record = new JavaScriptSerializer().Serialize(new { name, modId, fileId });

            // Outermost .uplugin files only; one nested in another plugin belongs to that plugin.
            string[] plugins = Directory.GetFiles(unpacked, "*.uplugin", SearchOption.AllDirectories);
            string[] dirs = plugins.Select(Path.GetDirectoryName).ToArray();
            plugins = plugins.Where(p => !dirs.Any(d => Path.GetDirectoryName(p).StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase))).ToArray();
            if (plugins.Length > 0)
            {
                foreach (string plugin in plugins)
                {
                    string source = Path.GetDirectoryName(plugin);
                    File.WriteAllText(Path.Combine(source, RecordFile), record);
                    Swap(game, "plugins", Path.GetFileNameWithoutExtension(plugin), source, staging);
                }
                return;
            }

            string[] paks = Directory.GetFiles(unpacked, "*.*", SearchOption.AllDirectories)
                .Where(f => PakExtensions.Contains(Path.GetExtension(f).ToLowerInvariant())).ToArray();
            string folder = Path.Combine(staging, "paks");
            Directory.CreateDirectory(folder);
            foreach (string f in paks) File.Move(f, Path.Combine(folder, Path.GetFileName(f)));
            File.WriteAllText(Path.Combine(folder, RecordFile), record);
            // Named by mod id, so an update replaces the old paks instead of loading beside them.
            Swap(game, "paks", "cf-" + modId, folder, staging);
        }

        // Puts a new version in place of the old one, and puts the old one back if that fails. A disabled mod stays disabled.
        static void Swap(string game, string type, string file, string source, string staging)
        {
            string root = Root(game, type, !Directory.Exists(Path.Combine(Root(game, type, false), file)));
            string dest = Path.Combine(root, file), backup = Path.Combine(staging, "old-" + Guid.NewGuid().ToString("N"));
            bool replaced = Directory.Exists(dest);
            if (replaced) Move(root, backup, file);
            try
            {
                Directory.CreateDirectory(root);
                Directory.Move(source, dest);
            }
            catch
            {
                if (replaced) Directory.Move(Path.Combine(backup, file), dest);
                throw;
            }
        }

        // Temporary folder on the game's own drive, so mods can be moved instead of copied.
        internal static void WithStaging(string game, Action<string> work)
        {
            string staging = Path.Combine(game, DisabledRoot, ".staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try { work(staging); }
            finally { try { Directory.Delete(staging, true); } catch { } }
        }

        // Extracts entry by entry, refusing paths that escape the target folder ("zip slip").
        static void Extract(string zip, string target)
        {
            string root = Path.GetFullPath(target) + "\\";
            Directory.CreateDirectory(root);
            using (ZipArchive archive = ZipFile.OpenRead(zip))
                foreach (ZipArchiveEntry e in archive.Entries)
                {
                    string path = Path.GetFullPath(Path.Combine(root, e.FullName));
                    if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("The mod archive contains an unsafe path: " + e.FullName);
                    if (e.FullName.EndsWith("/") || e.FullName.EndsWith("\\")) { Directory.CreateDirectory(path); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    e.ExtractToFile(path, true);
                }
        }

        // ---- Talking to the API mod (docs/PROTOCOL.md) ----

        internal static object TakeRequest()
        {
            string file = Path.Combine(BridgeDir, "request.json");
            if (!File.Exists(file)) return null;
            // A request left behind while the app wasn't running must not run later.
            bool stale = DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromSeconds(30);
            Dictionary<string, object> request = null;
            try { request = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file)); }
            catch (Exception) { if (!stale) return null; } // the game may still be writing it
            if (request == null && !stale) return null;
            File.Delete(file);
            return stale ? null : request;
        }

        internal static object Configs()
        {
            string dir = Path.Combine(BridgeDir, "configs");
            if (!Directory.Exists(dir)) return new object[0];
            return Directory.GetFiles(dir, "*.json").OrderBy(f => f).Select(f => new {
                mod = Path.GetFileNameWithoutExtension(f),
                schema = ReadJson(f),
                values = ReadJson(Path.Combine(BridgeDir, "values", Path.GetFileName(f)))
            }).ToArray();
        }

        // ---- Small helpers ----

        static bool Exists(string path) { return File.Exists(path) || Directory.Exists(path); }

        static string SafeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Trim('.', ' ') == "" || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new Exception("Invalid name: " + name);
            return name;
        }

        static string Text(Dictionary<string, object> d, string key)
        {
            object v;
            return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : "";
        }

        static Dictionary<string, object> ReadJson(string file)
        {
            try { return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(file)) ?? new Dictionary<string, object>(); }
            catch { return new Dictionary<string, object>(); } // missing or broken: treated as empty
        }

        // The game never sees a half-written file.
        static void WriteAtomic(string file, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string temp = file + ".tmp";
            File.WriteAllText(temp, text);
            for (int tries = 0; ; tries++)
                try
                {
                    if (File.Exists(file)) File.Replace(temp, file, null); else File.Move(temp, file);
                    return;
                }
                catch (IOException) { if (tries == 5) throw; Thread.Sleep(50); } // the game may be reading it right now
        }
    }
}

// Everything the app needs that JavaScript in Overwolf can't do: unzip, move and delete mod files.
// Overwolf exposes the public methods to JS. Every callback gets one JSON string:
//   {"ok":true,"data":...}  or  {"ok":false,"message":"..."}
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace SN2
{
    public class ModPlugin
    {
        const string SteamAppId = "1962700";
        const string GameProcess = "Subnautica2-Win64-Shipping";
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
            Run(callback, () => Download(Game(game), url, modId, fileId, name));
        }
        public void SetEnabled(string game, string id, bool enabled, Action<object> callback)
        {
            Run(callback, () => { Toggle(Game(game), id, enabled); return null; });
        }
        public void Uninstall(string game, string id, Action<object> callback)
        {
            Run(callback, () => { Remove(Game(game), id); return null; });
        }
        public void ReadRequest(Action<object> callback) { Run(callback, TakeRequest); }
        public void WriteStatus(string json, Action<object> callback)
        {
            Run(callback, () => { WriteAtomic(Path.Combine(BridgeDir, "status.json"), json); return null; });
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
            string launcher = Path.Combine(Path.GetDirectoryName(Game(exe)), "Subnautica2.exe");
            Process.Start(new ProcessStartInfo(launcher) { WorkingDirectory = Path.GetDirectoryName(launcher), UseShellExecute = true });
        }

        // ---- Installed mods ----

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
            return new Dictionary<string, object> {
                { "id", type + "/" + file }, { "type", type }, { "name", name == "" ? file : name }, { "version", version },
                { "enabled", enabled }, { "modId", modId }, { "fileId", fileId }, { "readOnly", type == "ue4ss" } };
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
            // Move first: it fails as a whole when the game has a file open, where a delete would stop halfway.
            WithStaging(game, staging => Move(root, staging, file));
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

        static object Download(string game, string url, int modId, int fileId, string name)
        {
            Uri uri;
            if (!Uri.TryCreate((url ?? "").Replace(" ", "%20"), UriKind.Absolute, out uri) || uri.Scheme != "https"
                || !AllowedHosts.Contains(uri.Host.ToLowerInvariant()) || !uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new Exception("Only .zip files from CurseForge can be installed.");
            WithStaging(game, staging =>
            {
                string zip = Path.Combine(staging, "mod.zip");
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                using (var web = new WebClient()) web.DownloadFile(uri, zip);
                InstallZip(game, zip, staging, modId, fileId, name);
            });
            return null;
        }

        internal static void InstallZip(string game, string zip, string staging, int modId, int fileId, string name)
        {
            string unpacked = Path.Combine(staging, "x");
            Extract(zip, unpacked);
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
            bool logicMod = paks.Any(f => f.IndexOf("\\LogicMods\\", StringComparison.OrdinalIgnoreCase) >= 0);
            if (logicMod || !paks.Any(f => f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)))
                throw new Exception(name + " is not a plugin or pak mod (probably a UE4SS mod). Install it with the CurseForge app.");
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
            return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : "";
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
            if (File.Exists(file)) File.Replace(temp, file, null); else File.Move(temp, file);
        }
    }
}

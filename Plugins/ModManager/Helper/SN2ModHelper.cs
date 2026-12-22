// SN2 Mod Manager helper. The game can't write mod files, so for an install or restart it writes
// Mods\ModManager\Helper\request.json and starts this exe, which does the work without any window and
// answers in status.json. The game polls that file and shows its own popups.
//   {"action":"install","requestId":"...","modId":1,"fileId":2,"url":"https://edge.forgecdn.net/....zip"}
//   {"action":"restart","requestId":"..."}
// Build (no extra runtime, uses the .NET Framework that ships with Windows):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe -target:winexe -out:SN2ModHelper.exe
//     -r:System.IO.Compression.dll -r:System.IO.Compression.FileSystem.dll -r:System.Web.Extensions.dll SN2ModHelper.cs
// Test without the game: SN2ModHelper.exe --test <a Mods folder holding ModManager\Helper\request.json>
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Web.Script.Serialization;
using Microsoft.Win32;

static class SN2ModHelper
{
    const string GameProcess = "Subnautica2-Win64-Shipping";
    // Only CurseForge's own file servers.
    static readonly string[] AllowedHosts = { "edge.forgecdn.net", "mediafilez.forgecdn.net" };
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    static int Main(string[] args)
    {
        bool test = args.Length == 2 && args[0] == "--test";
        // Normal run: <exe>\..\.. is the game's Mods folder.
        string modsDir = test ? Path.GetFullPath(args[1]) : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", ".."));
        string helperDir = Path.Combine(modsDir, "ModManager", "Helper");
        string requestFile = Path.Combine(helperDir, "request.json");

        // Earlier helper versions registered an sn2mm:// link; nothing uses it any more.
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\sn2mm", false); } catch { }

        Dictionary<string, object> req;
        try { req = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(requestFile)); File.Delete(requestFile); }
        catch { WriteIndex(modsDir); return 0; } // started without a request: just refresh the index

        string requestId = Get(req, "requestId");
        var status = new Dictionary<string, object> { { "requestId", requestId }, { "ok", false }, { "message", "" }, { "name", "" } };
        try
        {
            if (!string.Equals(Path.GetFileName(modsDir), "Mods", StringComparison.OrdinalIgnoreCase))
                throw new Exception("The helper must stay in Mods\\ModManager\\Helper.");
            switch (Get(req, "action"))
            {
                case "install":
                    status["name"] = Install(Get(req, "url"), Get(req, "modId"), Get(req, "fileId"), modsDir);
                    status["ok"] = true;
                    break;
                case "restart":
                    if (!test) Restart(modsDir);
                    status["ok"] = true;
                    break;
                default:
                    throw new Exception("Unknown request.");
            }
        }
        catch (Exception e)
        {
            status["message"] = e.Message;
        }
        File.WriteAllText(Path.Combine(helperDir, "status.json"), Json.Serialize(status));
        if (test) Console.WriteLine(Json.Serialize(status));
        return (bool)status["ok"] ? 0 : 1;
    }

    static string Get(Dictionary<string, object> d, string key)
    {
        object v;
        return d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : "";
    }

    // Waits for the game to close (it quits right after asking), then starts it again.
    static void Restart(string modsDir)
    {
        foreach (Process p in Process.GetProcessesByName(GameProcess))
            try { p.WaitForExit(60000); } catch { }
        string exe = Path.GetFullPath(Path.Combine(modsDir, "..", "..", "Subnautica2.exe"));
        Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe), UseShellExecute = true });
    }

    // Returns the installed mod's display name.
    static string Install(string url, string modId, string fileId, string modsDir)
    {
        Uri uri;
        if (!Uri.TryCreate(url.Replace(" ", "%20"), UriKind.Absolute, out uri) || uri.Scheme != "https"
            || !AllowedHosts.Contains(uri.Host.ToLowerInvariant()) || !uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Only .zip files from CurseForge can be installed.");
        string fileName = Uri.UnescapeDataString(uri.Segments.Last());
        string name = Path.GetFileNameWithoutExtension(fileName);

        string temp = Path.Combine(Path.GetTempPath(), "sn2mm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            string zip = Path.Combine(temp, "mod.zip"), unpacked = Path.Combine(temp, "x");
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            try { using (WebClient wc = new WebClient()) wc.DownloadFile(uri, zip); }
            catch (WebException e) { throw new Exception("Download failed: " + e.Message); }
            Extract(zip, unpacked);

            // One record per install; WriteIndex gathers them for the in-game Installed page.
            Func<string, string> record = location => Json.Serialize(new Dictionary<string, object> {
                { "name", name }, { "fileName", fileName }, { "modId", Num(modId) }, { "fileId", Num(fileId) }, { "location", location } });

            string[] plugins = Directory.GetFiles(unpacked, "*.uplugin", SearchOption.AllDirectories);
            if (plugins.Length > 0)
            {
                // Plugin mod: Mods\<PluginName>\ (the folder that holds the .uplugin)
                foreach (string p in plugins)
                {
                    string dest = Path.Combine(modsDir, Path.GetFileNameWithoutExtension(p));
                    Clear(dest, name);
                    CopyDir(Path.GetDirectoryName(p), dest);
                    File.WriteAllText(Path.Combine(dest, "mm_install.json"), record("Mods\\" + Path.GetFileName(dest)));
                }
            }
            else
            {
                // Pak mod: Content\Paks\~mods\cf-<modId>\. Named by mod id, so an update replaces the old paks
                // instead of loading two versions side by side.
                string[] paks = Directory.GetFiles(unpacked, "*.*", SearchOption.AllDirectories)
                    .Where(f => new[] { ".pak", ".ucas", ".utoc", ".sig" }.Contains(Path.GetExtension(f).ToLowerInvariant())).ToArray();
                if (!paks.Any(f => f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)))
                    throw new Exception(name + " is not a plugin or pak mod (probably a UE4SS mod). Install it with the CurseForge app.");
                string folder = Num(modId) > 0 ? "cf-" + Num(modId) : name;
                string dest = Path.Combine(modsDir, "..", "Content", "Paks", "~mods", folder);
                Clear(dest, name);
                Directory.CreateDirectory(dest);
                foreach (string f in paks) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), true);
                File.WriteAllText(Path.Combine(dest, "mm_install.json"), record("Content\\Paks\\~mods\\" + folder));
            }
            WriteIndex(modsDir);
            return name;
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    // Mods\ModManager\Helper\installed.json, read by the in-game Installed page with JSON FromFile:
    //   "mods": every mm_install.json still on disk
    //   "view": per mod type a count and a ready-to-show list in DT_MM_RichTextStyles markup
    static void WriteIndex(string modsDir)
    {
        string game = Path.GetFullPath(Path.Combine(modsDir, ".."));
        string paks = Path.Combine(game, "Content", "Paks", "~mods"), logic = Path.Combine(game, "Content", "Paks", "LogicMods");
        var records = new[] { modsDir, paks, logic }.Where(Directory.Exists)
            .SelectMany(d => Directory.GetDirectories(d))
            .Select(d => Path.Combine(d, "mm_install.json")).Where(File.Exists)
            .Select(f => File.ReadAllText(f).Trim());

        var view = new Dictionary<string, object>();
        Action<string, List<string>> group = (key, items) => {
            view[key + "Count"] = items.Count;
            view[key + "Text"] = items.Count == 0 ? "<Small>None installed</>" : string.Join("\n\n", items);
        };
        group("plugins", Plugins(modsDir));
        group("paks", Paks(paks, "Content\\Paks\\~mods"));
        group("blueprints", Paks(logic, "Content\\Paks\\LogicMods"));
        group("ue4ss", Ue4ss(Path.Combine(game, "Binaries", "Win64")));

        string dir = Path.Combine(modsDir, "ModManager", "Helper");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "installed.json"),
            "{\"mods\":[" + string.Join(",", records) + "],\"view\":" + Json.Serialize(view) + "}");
    }

    // One list entry: name and version on the first line, where it lives and where it came from below.
    static string Entry(string name, string version, string detail)
    {
        return "<B>" + Esc(name) + "</>" + (version == "" ? "" : "   <Small>" + Esc(version) + "</>") + "\n<Small>" + Esc(detail) + "</>";
    }
    static string Esc(string s) { return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"); }
    static string Source(string folder) { return File.Exists(Path.Combine(folder, "mm_install.json")) ? "installed from CurseForge" : "added manually"; }

    static List<string> Plugins(string modsDir)
    {
        var list = new List<string>();
        if (!Directory.Exists(modsDir)) return list;
        foreach (string d in Directory.GetDirectories(modsDir).OrderBy(x => x))
            foreach (string up in Directory.GetFiles(d, "*.uplugin"))
            {
                Dictionary<string, object> desc;
                try { desc = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(up)); } catch { desc = new Dictionary<string, object>(); }
                string name = Get(desc, "FriendlyName"); if (name == "") name = Path.GetFileNameWithoutExtension(up);
                bool self = Path.GetFileName(d).Equals("ModManager", StringComparison.OrdinalIgnoreCase);
                list.Add(Entry(name, Get(desc, "VersionName"), "Mods\\" + Path.GetFileName(d) + "  ·  " + (self ? "this mod" : Source(d))));
            }
        return list;
    }

    // A pak mod is a subfolder (one mod, maybe several paks) or a loose .pak file.
    static List<string> Paks(string root, string shown)
    {
        var list = new List<string>();
        if (!Directory.Exists(root)) return list;
        foreach (string d in Directory.GetDirectories(root).OrderBy(x => x))
        {
            if (Directory.GetFiles(d, "*.pak", SearchOption.AllDirectories).Length == 0) continue;
            string name = Path.GetFileName(d);
            try { name = Get(Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(d, "mm_install.json"))), "name"); } catch { }
            list.Add(Entry(name, "", shown + "\\" + Path.GetFileName(d) + "  ·  " + Source(d)));
        }
        foreach (string p in Directory.GetFiles(root, "*.pak").OrderBy(x => x))
        {
            string name = Path.GetFileNameWithoutExtension(p);
            if (name.EndsWith("_P", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 2);
            list.Add(Entry(name, "", shown + "\\" + Path.GetFileName(p) + "  ·  added manually"));
        }
        return list;
    }

    // UE4SS keeps its Lua/C++ mods in Binaries\Win64\ue4ss\Mods (older builds: Binaries\Win64\Mods).
    // A mod runs if its folder has enabled.txt or mods.txt says "<Name> : 1".
    static readonly string[] Ue4ssBuiltIn = { "shared", "BPModLoaderMod", "BPML_GenericFunctions", "CheatManagerEnablerMod", "ConsoleCommandsMod",
        "ConsoleEnablerMod", "Keybinds", "LineTraceMod", "SplitScreenMod", "jsbLuaProfilerMod", "ActorDumperMod" };
    static List<string> Ue4ss(string win64)
    {
        var list = new List<string>();
        foreach (string root in new[] { Path.Combine(win64, "ue4ss", "Mods"), Path.Combine(win64, "Mods") }.Where(Directory.Exists))
        {
            var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string modsTxt = Path.Combine(root, "mods.txt");
            if (File.Exists(modsTxt))
                foreach (string line in File.ReadAllLines(modsTxt))
                {
                    string[] kv = line.Split(':');
                    if (kv.Length == 2 && kv[1].Trim() == "1") on.Add(kv[0].Trim());
                }
            foreach (string d in Directory.GetDirectories(root).OrderBy(x => x))
            {
                string name = Path.GetFileName(d);
                if (Ue4ssBuiltIn.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                bool enabled = on.Contains(name) || File.Exists(Path.Combine(d, "enabled.txt"));
                string shown = root.Substring(win64.Length - "Binaries\\Win64".Length);
                list.Add(Entry(name, enabled ? "enabled" : "disabled", shown + "\\" + name + "  ·  " + Source(d)));
            }
        }
        return list;
    }

    // Extracts entry by entry, refusing paths that escape the target folder ("zip slip").
    static void Extract(string zip, string target)
    {
        string root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        using (ZipArchive a = ZipFile.OpenRead(zip))
            foreach (ZipArchiveEntry e in a.Entries)
            {
                string path = Path.GetFullPath(Path.Combine(root, e.FullName));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("The mod archive contains an unsafe path: " + e.FullName);
                if (e.FullName.EndsWith("/") || e.FullName.EndsWith("\\")) { Directory.CreateDirectory(path); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                e.ExtractToFile(path, true);
            }
    }

    // Removes the previous version; the running game keeps its loaded mod files locked.
    static void Clear(string dir, string name)
    {
        if (!Directory.Exists(dir)) return;
        try { Directory.Delete(dir, true); }
        catch (Exception e)
        {
            if (!(e is IOException || e is UnauthorizedAccessException)) throw;
            throw new Exception(name + " is loaded by the game right now. Close Subnautica 2 and install again to update it.");
        }
    }

    static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (string d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }

    static long Num(string s) { long n; return long.TryParse(s, out n) ? n : 0; }
}

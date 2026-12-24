// Self-check for ModPlugin on a fake game folder. Run by build.ps1.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using SN2;

static class Test
{
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAILED: " + what); Console.WriteLine("ok  " + what); }
    static bool Throws(Action a) { try { a(); return false; } catch { return true; } }

    static string Zip(string dir, params string[] entries)
    {
        string path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            foreach (string e in entries)
                using (var w = new StreamWriter(zip.CreateEntry(e.Split('|')[0]).Open())) w.Write(e.Contains("|") ? e.Split('|')[1] : "x");
        return path;
    }

    static int Main()
    {
        string temp = Path.Combine(Path.GetTempPath(), "sn2test-" + Guid.NewGuid().ToString("N"));
        string game = Path.Combine(temp, "Subnautica2", "Subnautica2");
        Directory.CreateDirectory(Path.Combine(game, @"Content\Paks"));
        ModPlugin.BridgeDir = Path.Combine(temp, "bridge");
        try
        {
            Func<string, Dictionary<string, object>> find = id => ModPlugin.List(game).FirstOrDefault(m => (string)m["id"] == id);
            Action<string, int> install = (zip, file) => ModPlugin.WithStaging(game, s => ModPlugin.InstallZip(game, zip, s, 7, file, "My mod"));

            Check(ModPlugin.Game(Path.Combine(temp, "Subnautica2")) == game, "finds the game from the install folder");
            Check(ModPlugin.Game(Path.Combine(game, @"Binaries\Win64\g.exe")) == game, "finds the game from the exe path");
            Check(Throws(() => ModPlugin.Game(temp)), "rejects another folder");

            install(Zip(temp, "Foo/Foo.uplugin|{\"FriendlyName\":\"Foo mod\",\"VersionName\":\"1.0\"}", "Foo/Content/a.pak"), 1);
            Check((string)find("plugins/Foo")["name"] == "Foo mod" && (int)find("plugins/Foo")["modId"] == 7, "installs and lists a plugin mod");

            ModPlugin.Toggle(game, "plugins/Foo", false);
            Check(!(bool)find("plugins/Foo")["enabled"] && !Directory.Exists(Path.Combine(game, @"Mods\Foo")), "disables a mod");
            install(Zip(temp, "Foo.uplugin|{\"VersionName\":\"2.0\"}"), 2);
            Check((string)find("plugins/Foo")["version"] == "2.0" && !(bool)find("plugins/Foo")["enabled"], "an update keeps the mod disabled");
            ModPlugin.Toggle(game, "plugins/Foo", true);
            Check((bool)find("plugins/Foo")["enabled"], "enables a mod");

            using (File.Open(Path.Combine(game, @"Mods\Foo\Foo.uplugin"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Check(Throws(() => ModPlugin.Remove(game, "plugins/Foo")), "refuses to delete a mod that is in use");
                Check(Throws(() => install(Zip(temp, "Foo.uplugin|{\"VersionName\":\"3.0\"}"), 3)), "refuses to update a mod that is in use");
            }
            Check((string)find("plugins/Foo")["version"] == "2.0", "a refused delete or update leaves the mod whole");
            ModPlugin.Remove(game, "plugins/Foo");
            Check(find("plugins/Foo") == null, "deletes a mod");
            string deleted = (string)ModPlugin.Deleted(game).Single()["key"];
            ModPlugin.RestoreDeleted(game, deleted);
            Check((bool)find("plugins/Foo")["enabled"] && File.Exists(Path.Combine(game, @"Mods\Foo\Foo.uplugin")) && ModPlugin.Deleted(game).Count == 0, "restores a deleted mod");
            Check(Throws(() => ModPlugin.RestoreDeleted(game, "..")), "rejects an unsafe restore");

            // Waiting changes
            bool running = true;
            ModPlugin.GameRunning = () => running;
            Func<string, string> wait = zip => { string to = Path.Combine(game, @"ModsDisabled\.waiting\" + Path.GetFileName(zip)); Directory.CreateDirectory(Path.GetDirectoryName(to)); File.Move(zip, to); return to; };
            ModPlugin.QueueInstall(game, wait(Zip(temp, "Bar.uplugin|{\"VersionName\":\"1.0\"}")), 8, 1, "Bar");
            ModPlugin.QueueToggle(game, "plugins/Foo", false);
            ModPlugin.ApplyChanges(game);
            Check(ModPlugin.Waiting(game).Count == 2 && find("plugins/Bar") == null && (bool)find("plugins/Foo")["enabled"], "changes wait while the game runs");
            string published = File.ReadAllText(Path.Combine(ModPlugin.BridgeDir, "installed.json"));
            Check(published.Contains("\"plugins/Foo\"") && published.Contains("\"install/8\""), "publishes installed mods and waiting changes");
            ModPlugin.QueueToggle(game, "plugins/Foo", true);
            Check(ModPlugin.Waiting(game).Count == 1, "undoing a change removes it from the queue");
            ModPlugin.QueueDelete(game, "plugins/Foo");
            running = false;
            using (File.Open(Path.Combine(game, @"Mods\Foo\Foo.uplugin"), FileMode.Open, FileAccess.Read, FileShare.Read))
                ModPlugin.ApplyChanges(game);
            Check(find("plugins/Bar") != null && find("plugins/Foo") != null && (string)ModPlugin.Waiting(game).Single()["error"] != "", "one failed change doesn't stop the others and stays waiting");
            ModPlugin.ApplyChanges(game);
            Check(find("plugins/Foo") == null && ModPlugin.Waiting(game).Count == 0, "a failed change is tried again");
            Check(!Directory.GetFiles(Path.Combine(game, @"ModsDisabled\.waiting"), "*.zip").Any(), "removes used downloads");
            ModPlugin.QueueInstall(game, wait(Zip(temp, "Baz.uplugin")), 9, 1, "Baz");
            ModPlugin.Unqueue(game, "install/9");
            Check(ModPlugin.Waiting(game).Count == 0 && !Directory.GetFiles(Path.Combine(game, @"ModsDisabled\.waiting"), "*.zip").Any(), "cancels an install");
            string trash = Path.Combine(game, @"ModsDisabled\.deleted");
            string old = Path.Combine(trash, DateTime.UtcNow.AddDays(-31).ToString("yyyyMMddHHmmss") + "-old");
            Directory.CreateDirectory(old);
            ModPlugin.ApplyChanges(game);
            Check(!Directory.Exists(old) && ModPlugin.Deleted(game).Count == 1, "clears only mods deleted over 30 days ago");

            // Start without mods
            install(Zip(temp, "On.uplugin"), 1); install(Zip(temp, "Off.uplugin"), 1);
            ModPlugin.Toggle(game, "plugins/Off", false);
            bool started = false;
            ModPlugin.StartGame = g => { started = true; ModPlugin.ApplyChanges(game); Check(!(bool)find("plugins/On")["enabled"], "mods stay off while the game starts"); running = true; };
            ModPlugin.Launch(game, true, 1000);
            ModPlugin.ApplyChanges(game);
            Check(started && !(bool)find("plugins/On")["enabled"], "starts without mods");
            Check(Throws(() => ModPlugin.Launch(game, false, 1000)), "refuses to start twice");
            running = false;
            ModPlugin.ApplyChanges(game);
            Check((bool)find("plugins/On")["enabled"] && !(bool)find("plugins/Off")["enabled"] && ModPlugin.Waiting(game).Count == 0, "turns only the right mods on again");
            ModPlugin.StartGame = g => { };
            Check(Throws(() => ModPlugin.Launch(game, true, 300)) && (bool)find("plugins/On")["enabled"], "puts mods back when the game does not start");
            ModPlugin.StartGame = g => { throw new Exception("no launcher"); };
            Check(Throws(() => ModPlugin.Launch(game, true, 300)) && (bool)find("plugins/On")["enabled"], "puts mods back when the launcher fails");
            using (File.Open(Path.Combine(game, @"Mods\On\On.uplugin"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Check(Throws(() => ModPlugin.Launch(game, true, 300)), "a locked mod stops the start");
            ModPlugin.ApplyChanges(game);
            Check(new[] { "On", "Bar" }.All(n => (bool)find("plugins/" + n)["enabled"]) && ModPlugin.Waiting(game).Count == 0, "and every mod is back on");

            // Updates and the in-game menu
            string answer = null;
            new ModPlugin().SetUpdates(game, "{\"7\":5,\"8\":1}", r => answer = (string)r);
            SpinWait.SpinUntil(() => answer != null, 5000);
            Check((int)find("plugins/On")["updateFileId"] == 5 && (int)find("plugins/Bar")["updateFileId"] == 0, "marks only mods with a newer file");
            install(Zip(temp, "ModManager.uplugin"), 1);
            string menu = Zip(temp, "ModMenuSN2/ModMenuSN2.uplugin");
            ModPlugin.QueueMenu(game, menu);
            ModPlugin.ApplyChanges(game);
            Check((bool)find("plugins/ModMenuSN2")["enabled"] && !(bool)find("plugins/ModManager")["enabled"] && File.Exists(menu), "adds the in-game menu and turns the old one off");

            install(Zip(temp, "a/b.pak", "a/b.utoc", "readme.txt"), 1);
            Check(File.Exists(Path.Combine(game, @"Content\Paks\~mods\cf-7\b.utoc")) && find("paks/cf-7") != null, "installs a pak mod");
            Check(Throws(() => install(Zip(temp, "LogicMods/b.pak"), 1)), "rejects a UE4SS blueprint mod");
            Check(Throws(() => install(Zip(temp, "../../evil.pak"), 1)) && !File.Exists(Path.Combine(game, "evil.pak")), "rejects a zip that escapes its folder");

            string loose = Path.Combine(game, @"Content\Paks\~mods\Loose");
            File.WriteAllText(loose + ".pak", "x"); File.WriteAllText(loose + ".ucas", "x"); File.WriteAllText(loose + "2.pak", "x");
            ModPlugin.Toggle(game, "paks/Loose.pak", false);
            Check(!File.Exists(loose + ".ucas") && File.Exists(loose + "2.pak"), "a loose pak moves with its own files only");

            foreach (string bad in new[] { "plugins/..", "plugins/", "paks/..\\x", "ue4ss/x", "x", null })
                Check(Throws(() => ModPlugin.Remove(game, bad)), "rejects mod id " + (bad ?? "null"));
            Check(!Directory.GetDirectories(Path.Combine(game, "ModsDisabled"), ".staging-*").Any(), "leaves no temporary folders");

            Directory.CreateDirectory(ModPlugin.BridgeDir);
            string request = Path.Combine(ModPlugin.BridgeDir, "request.json");
            File.WriteAllText(request, "{\"requestId\":");
            Check(ModPlugin.TakeRequest() == null && File.Exists(request), "waits for a half-written request");
            File.WriteAllText(request, "{\"requestId\":\"1\",\"action\":\"ping\"}");
            Check(ModPlugin.TakeRequest() != null && !File.Exists(request), "takes a request once");
            File.WriteAllText(request, "{\"requestId\":\"1\",\"action\":\"ping\"}");
            File.SetLastWriteTimeUtc(request, DateTime.UtcNow.AddMinutes(-5));
            Check(ModPlugin.TakeRequest() == null && !File.Exists(request), "drops an old request");

            string reply = null;
            new ModPlugin().SaveConfig("Foo", "{\"speed\":2}", r => reply = (string)r);
            SpinWait.SpinUntil(() => reply != null, 5000);
            Check(reply == "{\"ok\":true,\"data\":null}" && File.ReadAllText(Path.Combine(ModPlugin.BridgeDir, @"values\Foo.json")) == "{\"speed\":2}", "saves config values");
            reply = null;
            new ModPlugin().SaveConfig("..\\Foo", "{}", r => reply = (string)r);
            SpinWait.SpinUntil(() => reply != null, 5000);
            Check(reply.StartsWith("{\"ok\":false"), "rejects an unsafe config name");
            return 0;
        }
        catch (Exception e) { Console.WriteLine(e.Message); return 1; }
        finally { Directory.Delete(temp, true); }
    }
}

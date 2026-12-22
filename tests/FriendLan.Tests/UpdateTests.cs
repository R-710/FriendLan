using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using FriendLan;

internal static class UpdateTests
{
    public static async Task<int> RunAsync()
    {
        int checks = 0;
        void Check(bool condition, string label) { if (!condition) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); }
        void Reject(Action action, string label) { try { action(); } catch (Exception ex) when (ex is IOException or FormatException) { Check(true,label); return; } throw new Exception("FAIL: " + label); }
        string folder = Path.Combine(Path.GetTempPath(), "FriendLan-update-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string JsonRelease(string owner = Updates.Repository, bool preview = false) => JsonSerializer.Serialize(new
            {
                tag_name = "v0.6.0", draft = false, prerelease = preview,
                assets = new[] { new { name = Updates.ArchiveName, size = 123, browser_download_url = $"https://github.com/{owner}/releases/download/v0.6.0/{Updates.ArchiveName}" },
                                new { name = "SHA256SUMS.txt", size = 100, browser_download_url = $"https://github.com/{owner}/releases/download/v0.6.0/SHA256SUMS.txt" } }
            });
            Check(Updates.ParseRelease(JsonRelease(), new Version(0,5,0))?.Version == new Version(0,6,0,0), "new stable GitHub release is detected");
            Check(Updates.ParseRelease(JsonRelease(), new Version(0,6,0,0)) == null && Updates.ParseRelease(JsonRelease(), new Version(0,7,0)) == null,
                "updater never offers the same version or a downgrade");
            Check(Updates.ParseRelease(JsonRelease(preview:true), new Version(0,5)) == null, "prereleases are ignored");
            Reject(() => Updates.ParseRelease(JsonRelease("attacker/Other"), new Version(0,5)), "download URLs must belong to the configured repository");
            Reject(() => Updates.SafePath(folder, "../outside.exe"), "zip path traversal is rejected");
            Reject(() => Updates.SafePath(folder, "app/file.dll:payload"), "alternate data streams are rejected");
            string hash = new string('a',64);
            string Feed(string owner=Updates.Repository, string checksum="") => JsonSerializer.Serialize(new UpdateFeed(owner,"0.6.1","v0.6.1",Updates.ArchiveName,123,checksum=="" ? hash : checksum));
            Check(Updates.ParseFeed(Feed(),new Version(0,5))?.Version == new Version(0,6,1,0) && Updates.ParseFeed(Feed(),new Version(0,6,1))==null,
                "direct release feed supports updates without GitHub API and avoids reinstalling current version");
            Reject(() => Updates.ParseFeed(Feed("other/repo"),new Version(0,5)), "release feed must identify the configured repository");
            Reject(() => Updates.ParseFeed(Feed(checksum:"invalid"),new Version(0,5)), "release feed requires a valid SHA-256 checksum");
            Check(Updates.ReadChecksum(hash + "  FriendLan-Windows-x64.zip\n") == hash, "release archive checksum is parsed");
            Reject(() => Updates.ReadChecksum(hash + "  FriendLan-Windows-x64.zip\n" + hash + "  FriendLan-Windows-x64.zip\n"), "ambiguous checksums are rejected");

            var data = new Dictionary<string,byte[]>
            {
                ["FriendLan.exe"] = "test executable; never run"u8.ToArray(),
                ["FriendLan.dll"] = File.ReadAllBytes(typeof(Updates).Assembly.Location),
                ["wintun.dll"] = "test driver; never loaded"u8.ToArray(),
                ["update/Install-Update.ps1"] = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"update","Install-Update.ps1")),
                ["marker.txt"] = "new version"u8.ToArray()
            };
            var manifest = new UpdateManifest(Updates.CurrentVersion.ToString(), data.Select(p => new UpdateFile(p.Key, Convert.ToHexString(SHA256.HashData(p.Value)), p.Value.Length)).ToArray());
            string zipFile = Path.Combine(folder,"update.zip");
            using (var zip = ZipFile.Open(zipFile,ZipArchiveMode.Create))
            {
                foreach (var item in data) { using var stream = zip.CreateEntry("app/"+item.Key).Open(); stream.Write(item.Value); }
                using var writer = new StreamWriter(zip.CreateEntry("app/update-manifest.json").Open()); writer.Write(JsonSerializer.Serialize(manifest));
            }
            string updateWork = Path.Combine(folder,"work");
            string stage = Path.Combine(updateWork,"stage"); Updates.ExtractVerified(zipFile,stage,Updates.CurrentVersion);
            Check(File.ReadAllText(Path.Combine(stage,"app","marker.txt")) == "new version", "verified archive is safely extracted");
            Reject(() => Updates.ExtractVerified(zipFile,Path.Combine(folder,"wrong-version"),new Version(Updates.CurrentVersion.Major+1,0,0)), "mismatched package version is rejected");

            string install = Path.Combine(folder,"installed"); Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(install,"marker.txt"),"old version");
            File.WriteAllText(Path.Combine(install,"client-settings.json"),"personal settings");
            Directory.CreateDirectory(Path.Combine(install,"logs")); File.WriteAllText(Path.Combine(install,"logs","personal.log"),"personal log");
            string stageRoot = Path.Combine(stage,"app");
            string plan = Path.Combine(folder,"plan.json");
            File.WriteAllText(plan,JsonSerializer.Serialize(new { WorkDirectory=updateWork,InstallDirectory=install,StageDirectory=stageRoot,ProcessId=int.MaxValue,Version=Updates.CurrentVersion.ToString(),ManifestSha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(stageRoot,"update-manifest.json")))) }));
            var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell","v1.0","powershell.exe")) { UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
            foreach (var arg in new[]{"-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",Path.Combine(AppContext.BaseDirectory,"update","Install-Update.ps1"),"-PlanFile",plan,"-NoRestart"}) info.ArgumentList.Add(arg);
            async Task<int> Install()
            {
                using var process = Process.Start(info)!; var output=process.StandardOutput.ReadToEndAsync(); var error=process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
                await output; await error; return process.ExitCode;
            }
            Check(await Install() == 0, "installer helper completes on a temporary installation without launching an app");
            using(var status = JsonDocument.Parse(File.ReadAllText(Path.Combine(install,"update-status.json"))))
            {
                if (!status.RootElement.GetProperty("Success").GetBoolean()) Console.Error.WriteLine(File.ReadAllText(Path.Combine(updateWork,"installer.log")));
                Check(status.RootElement.GetProperty("Success").GetBoolean() && File.ReadAllText(Path.Combine(install,"marker.txt")) == "new version", "installer replaces only verified application files");
            }
            Check(File.ReadAllText(Path.Combine(install,"client-settings.json")) == "personal settings" && File.ReadAllText(Path.Combine(install,"logs","personal.log")) == "personal log" &&
                  File.ReadAllText(Path.Combine(updateWork,"backup","marker.txt")) == "old version", "installer preserves personal data and creates a rollback backup");
            File.WriteAllText(Path.Combine(install,"FriendLan.exe"),"OLD EXECUTABLE");
            using(var held = new FileStream(Path.Combine(install,"wintun.dll"),FileMode.Open,FileAccess.Read,FileShare.Read))
                await Install();
            using(var status = JsonDocument.Parse(File.ReadAllText(Path.Combine(install,"update-status.json"))))
                Check(!status.RootElement.GetProperty("Success").GetBoolean() && File.ReadAllText(Path.Combine(install,"FriendLan.exe")) == "OLD EXECUTABLE",
                    "installer rolls back files already replaced when a later file is locked");
            File.WriteAllText(Path.Combine(stageRoot,"marker.txt"),"tampered"); await Install();
            using(var status = JsonDocument.Parse(File.ReadAllText(Path.Combine(install,"update-status.json"))))
                Check(!status.RootElement.GetProperty("Success").GetBoolean() && File.ReadAllText(Path.Combine(install,"marker.txt")) == "new version", "installer refuses changed staged files before replacing the client");
        }
        finally { if(Directory.Exists(folder)) Directory.Delete(folder,true); }
        return checks;
    }
}

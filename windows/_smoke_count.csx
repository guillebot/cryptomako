using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using CryptoMako.App;
using CryptoMako.Vault;

var sourceDir = Path.Combine(Path.GetTempPath(), "cm-count-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sourceDir);
for (var i = 0; i < 120; i++)
    await File.WriteAllTextAsync(Path.Combine(sourceDir, $"n{i:D3}.dat"), new string('x', 64));

var fixture = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Dev", "cryptomako", "fixtures", "vault"));
var pass = File.ReadAllText(Path.Combine(fixture, "..", "PASSWORD")).Trim();
var vaultDir = Path.Combine(Path.GetTempPath(), "cm-count-vault-" + Guid.NewGuid().ToString("N"));
Copy(fixture, vaultDir);

var log = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA")!, "CryptoMako", "counting-smoke.log");
var lines = new List<string>();
await using var session = VaultSession.UnlockLocal(vaultDir, pass);
var progress = new Collector(u =>
{
    if (u.Phase != "scanning") return;
    var label = MainViewModel.BuildBackupProgressLabel(u);
    var line = $"{DateTime.Now:HH:mm:ss.fff} scanned={u.FilesScanned} bytes={u.BytesScanned} path={u.CurrentPath} label={label}";
    lines.Add(line);
    File.AppendAllText(log, line + Environment.NewLine);
});
var engine = new BackupSyncEngine();
var result = await engine.SyncAsync(session, sourceDir, "CountSmoke", new AppPreferences(), syncProgress: progress);
File.AppendAllText(log, $"DONE scanned={result.FilesScanned} updates={lines.Count}" + Environment.NewLine);
Console.WriteLine($"updates={lines.Count} files={result.FilesScanned}");
foreach (var l in lines.Take(5)) Console.WriteLine(l);
if (lines.Count > 5) Console.WriteLine("...");
foreach (var l in lines.TakeLast(3)) Console.WriteLine(l);

try { Directory.Delete(sourceDir, true); } catch {}
try { Directory.Delete(vaultDir, true); } catch {}

static void Copy(string src, string dst)
{
    Directory.CreateDirectory(dst);
    foreach (var dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(dir.Replace(src, dst));
    foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
    {
        var target = file.Replace(src, dst);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file, target, true);
    }
}

sealed class Collector : IProgress<BackupSyncProgressUpdate>
{
    private readonly Action<BackupSyncProgressUpdate> _a;
    public Collector(Action<BackupSyncProgressUpdate> a) => _a = a;
    public void Report(BackupSyncProgressUpdate value) => _a(value);
}

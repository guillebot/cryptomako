using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CryptoMako.App;
using CryptoMako.Vault;

var logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CryptoMako", "home-count-smoke.log");
File.WriteAllText(logPath, $"smoke start {DateTime.Now:o}{Environment.NewLine}");

var source = @"C:\Users\guill";
var fixture = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Dev", "cryptomako", "fixtures", "vault"));
var pass = File.ReadAllText(Path.Combine(fixture, "..", "PASSWORD")).Trim();
var vaultDir = Path.Combine(Path.GetTempPath(), "cm-home-count-vault-" + Guid.NewGuid().ToString("N"));
Copy(fixture, vaultDir);

using var cts = new CancellationTokenSource();
var labels = new List<string>();
var maxScanned = 0;
var hitAppData = false;

await using var session = VaultSession.UnlockLocal(vaultDir, pass);
var progress = new Collector(u =>
{
    if (u.Phase != "scanning") return;
    maxScanned = Math.Max(maxScanned, u.FilesScanned);
    var label = MainViewModel.BuildBackupProgressLabel(u);
    var line = $"{DateTime.Now:HH:mm:ss.fff}\t{label}";
    labels.Add(line);
    File.AppendAllText(logPath, line + Environment.NewLine);
    if ((u.CurrentPath ?? "").Contains("AppData", StringComparison.OrdinalIgnoreCase))
        hitAppData = true;
    // Prove past file 1 with live labels, then cancel before multi-GB upload.
    if (u.FilesScanned >= 80)
        cts.Cancel();
});

var engine = new BackupSyncEngine();
try
{
    var result = await engine.SyncAsync(session, source, "HomeCountSmoke", new AppPreferences(), syncProgress: progress, ct: cts.Token);
    File.AppendAllText(logPath, $"UNEXPECTED_COMPLETE scanned={result.FilesScanned}{Environment.NewLine}");
}
catch (OperationCanceledException)
{
    File.AppendAllText(logPath, $"CANCELLED_OK maxScanned={maxScanned} updates={labels.Count} hitAppData={hitAppData}{Environment.NewLine}");
}

Console.WriteLine($"maxScanned={maxScanned} updates={labels.Count} hitAppData={hitAppData}");
Console.WriteLine(File.ReadAllText(logPath));

try { Directory.Delete(vaultDir, true); } catch { }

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

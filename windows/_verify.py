from pathlib import Path

# Strip BOM from tests if present; verify content
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\tests\CryptoMako.Vault.Tests\CfApiFetchPlaceholdersTests.cs")
raw = p.read_bytes()
if raw.startswith(b"\xef\xbb\xbf"):
    raw = raw[3:]
    p.write_bytes(raw)
    print("stripped BOM")
text = raw.decode("utf-8")
print("test lines", len(text.splitlines()))
print("has TryMap test", "TryMapVaultCleartextToFsPath_MapsOrRejects" in text)
# show tail
print("---tail---")
print("\n".join(text.splitlines()[-25:]))

vm = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.App\MainViewModel.cs").read_text(encoding="utf-8")
print("VM lines", len(vm.splitlines()))
for needle in ["BackupOverlapWarning", "Re-read backup-sources.json", "HasBackupOverlapWarning", "FindOverlaps"]:
    print(needle, needle in vm)
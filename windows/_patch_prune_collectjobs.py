from pathlib import Path
path = Path(r"windows/src/CryptoMako.Vault/BackupSyncEngine.cs")
raw = path.read_bytes()
for enc in ("utf-8-sig", "utf-8", "cp1252", "latin-1"):
    try:
        text = raw.decode(enc)
        used = enc
        break
    except UnicodeDecodeError:
        continue
else:
    raise SystemExit("decode failed")
print("decoded as", used, "len", len(text))
start = text.index("    private static (List<PendingUpload> Jobs, int Skipped, long SkippedBytes) CollectJobs(")
# tolerate either \n or \r\n
markers = [
    "        return (jobs, skipped, skippedBytes);\r\n    }\r\n}",
    "        return (jobs, skipped, skippedBytes);\n    }\n}",
]
end = None
for marker in markers:
    idx = text.find(marker, start)
    if idx >= 0:
        end = idx + len(marker)
        break
if end is None:
    raise SystemExit("end marker not found")
new_method = open(r"windows\_collectjobs_new.cs", "r", encoding="utf-8").read()
if not new_method.endswith("\n}"):
    # ensure closes class
    pass
out = text[:start] + new_method
# ensure file ends with single newline after class close
if not out.rstrip().endswith("}"):
    raise SystemExit("bad end")
path.write_bytes(out.encode("utf-8"))
body = path.read_text(encoding="utf-8")
assert "dirs.Push" in body
assert "RecurseSubdirectories = false" in body
print("patched ok", path.stat().st_size)

from pathlib import Path
path = Path(r"windows/src/CryptoMako.App/MainViewModel.cs")
text = path.read_text(encoding="utf-8")
old = '''            if (u.FilesScanned <= 0)
                return "Counting local files...";
            var pathBit = string.IsNullOrWhiteSpace(u.CurrentPath) ? "" : " - " + u.CurrentPath;'''
new = '''            if (u.FilesScanned <= 0)
            {
                // Heartbeat while pruning excluded trees (AppData/node_modules) before first keep.
                if (!string.IsNullOrWhiteSpace(u.CurrentPath)
                    && !string.Equals(u.CurrentPath, ".", StringComparison.Ordinal))
                    return "Counting local files... - " + u.CurrentPath;
                return "Counting local files...";
            }
            var pathBit = string.IsNullOrWhiteSpace(u.CurrentPath) ? "" : " - " + u.CurrentPath;'''
if old not in text:
    raise SystemExit("label block not found")
path.write_text(text.replace(old, new, 1), encoding="utf-8", newline="\n")
print("label patched")

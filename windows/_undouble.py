from pathlib import Path

def undouble(path):
    raw = Path(path).read_bytes()
    # Collapse CRCRLF introduced by write_text translating already-CRLF text
    fixed = raw.replace(b"\r\r\n", b"\r\n")
    # Also handle LF-only doubled files: non-empty\n\n pattern wholesale is riskier.
    if fixed == raw:
        # Try text undouble: if nearly every non-empty line is followed by blank
        text = Path(path).read_text(encoding="utf-8")
        lines = text.splitlines()
        out = []
        i = 0
        while i < len(lines):
            out.append(lines[i])
            if i + 1 < len(lines) and lines[i] != "" and lines[i + 1] == "":
                # skip the inserted blank unless next-next is also blank (paragraph)
                if i + 2 < len(lines) and lines[i + 2] == "":
                    out.append("")  # keep one paragraph break
                    i += 2
                    while i < len(lines) and lines[i] == "":
                        i += 1
                    continue
                i += 2
                continue
            i += 1
        new = "\r\n".join(out) + "\r\n"
        Path(path).write_bytes(new.encode("utf-8"))
        return "text-undouble", len(lines), len(out)
    Path(path).write_bytes(fixed)
    return "crcrlf", raw.count(b"\r\r\n"), fixed.count(b"\r\n")

for p in [
    r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.App\MainViewModel.cs",
    r"C:\Users\guill\Dev\cryptomako\windows\tests\CryptoMako.Vault.Tests\CfApiFetchPlaceholdersTests.cs",
]:
    mode, a, b = undouble(p)
    lines = len(Path(p).read_text(encoding="utf-8").splitlines())
    print(p.split("\\")[-1], mode, a, b, "lines", lines)
    # show first 12
    for i, line in enumerate(Path(p).read_text(encoding="utf-8").splitlines()[:12], 1):
        print(f"  {i}|{line}")
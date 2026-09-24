from pathlib import Path
import re
p = Path(r"C:\Users\guill\Dev\cryptomako\windows\src\CryptoMako.Desktop\MainWindow.xaml.cs")
t = p.read_text(encoding="utf-8")
m = re.search(r"\r?\n    private async void OnExplorerConnectOrOpen\(object sender, RoutedEventArgs e\)\s*\{.*?\n    \}", t, re.S)
if not m:
    print("handler not found or already gone")
else:
    t = t[:m.start()] + t[m.end():]
    p.write_text(t, encoding="utf-8", newline="")
    print("removed dead OnExplorerConnectOrOpen")
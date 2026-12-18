"""Fetch pinned official Windows x64 artifacts. Does NOT run cores or install drivers."""
from pathlib import Path
from urllib.request import Request, urlopen
import hashlib
import io
import json
import zipfile
from concurrent.futures import ThreadPoolExecutor

ROOT = Path(__file__).resolve().parents[1]
PACKAGES = [
    ("xray", "https://github.com/XTLS/Xray-core/releases/download/v26.11.9/Xray-windows-64.zip",
     "1262522266337b824f07beb8e1375786b437683b3890105469088f8e17e0a69d", "xray.exe"),
    ("sing-box", "https://github.com/SagerNet/sing-box/releases/download/v1.14.9/sing-box-1.14.9-windows-amd64.zip",
     "51fe912f6b357aca1863a747e9e521603c922fdc1557eecbef5f1271186c76f1", "sing-box.exe"),
    ("wintun", "https://www.wintun.net/builds/wintun-0.14.1.zip",
     "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51", "wintun/bin/amd64/wintun.dll"),
]
SIZES = {"xray": 16697596, "sing-box": 33253213}
KNOWN_BINARIES = {"xray.exe": "1ca7a2cf61ba2c5d20b21a80d405b57933939751081cb289f07bd8ddf7cc3185"}


def download(url, package):
    if package not in SIZES:
        with urlopen(Request(url, headers={"User-Agent": "NOX-desktop-build"}), timeout=30) as response:
            return response.read(150_000_000)
    size = SIZES[package]
    cache = ROOT / "artifacts/native-downloads" / package
    cache.mkdir(parents=True, exist_ok=True)
    step = 1024 * 1024

    def part(start):
        end = min(start + step, size) - 1
        path = cache / f"{start}.part"
        if path.exists() and path.stat().st_size == end - start + 1:
            return path
        for attempt in range(3):
            try:
                request = Request(url + f"?download=1&part={start}&attempt={attempt}", headers={
                    "User-Agent": "NOX-desktop-build", "Range": f"bytes={start}-{end}", "Cache-Control": "no-cache"})
                with urlopen(request, timeout=30) as response:
                    if response.status != 206 or not response.headers.get("Content-Range", "").startswith(f"bytes {start}-{end}/"):
                        raise RuntimeError("Server did not honor byte range")
                    data = response.read(step + 1)
                if len(data) != end - start + 1:
                    raise RuntimeError("Truncated range")
                path.write_bytes(data)
                print(f"  {package}: block {start // step + 1} verified length", flush=True)
                return path
            except Exception:
                if attempt == 2:
                    raise
        raise RuntimeError("Download failed")

    with ThreadPoolExecutor(max_workers=8) as executor:
        parts = list(executor.map(part, range(0, size, step)))
    return b"".join(path.read_bytes() for path in parts)


def main():
    destination = ROOT / "native/win-x64"
    destination.mkdir(parents=True, exist_ok=True)
    licenses = destination / "licenses"
    licenses.mkdir(exist_ok=True)
    files = {}
    for package, url, expected, member in PACKAGES:
        name = Path(member).name
        existing = destination / name
        if name in KNOWN_BINARIES and existing.exists() and hashlib.sha256(existing.read_bytes()).hexdigest() == KNOWN_BINARIES[name]:
            files[name] = KNOWN_BINARIES[name]
            print(f"Already verified {name}", flush=True)
            continue
        print(f"Downloading {package} (official pinned archive)...", flush=True)
        data = download(url, package)
        if hashlib.sha256(data).hexdigest() != expected:
            raise RuntimeError(f"SHA-256 mismatch: {package}")
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            matches = [n for n in archive.namelist()
                       if n == member or ("/" not in member and Path(n).name.lower() == member)]
            if len(matches) != 1:
                raise RuntimeError(f"Ambiguous executable: {package}")
            binary = archive.read(matches[0])
            name = Path(member).name
            (destination / name).write_bytes(binary)
            files[name] = hashlib.sha256(binary).hexdigest()
            for entry in archive.namelist():
                if Path(entry).name.lower().startswith(("license", "copying")) and not entry.endswith("/"):
                    (licenses / f"{package}-{Path(entry).name}").write_bytes(archive.read(entry))
        print(f"Verified {name}: {files[name]}", flush=True)
    # Upstream source licenses are shipped even if an archive omits them.
    for name, url in [
        ("Xray-MPL-2.0.txt", "https://raw.githubusercontent.com/XTLS/Xray-core/v26.11.9/LICENSE"),
        ("sing-box-GPL-3.0.txt", "https://raw.githubusercontent.com/SagerNet/sing-box/v1.14.9/LICENSE"),
    ]:
        with urlopen(url, timeout=30) as response:
            (licenses / name).write_bytes(response.read())
    manifest = {"xray": "26.11.9", "singBox": "1.14.9", "wintun": "0.14.1", "files": files}
    (ROOT / "native/hashes.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    from fetch_hiddify import main as fetch_hiddify
    fetch_hiddify()
    print("Native binaries ready. No network settings were changed.", flush=True)


if __name__ == "__main__":
    main()

"""Pinned official Hiddify Windows distribution; never starts the core."""
import hashlib
import io
import json
import tarfile
from urllib.request import urlopen
from fetch_native import ROOT, SIZES, download

URL = "https://github.com/hiddify/hiddify-core/releases/download/v6.0.0/hiddify-lib-windows-amd64.tar.gz"
SHA256 = "bf19c8ba5d037fdf19a28fd4637a57e9efd844d5f3d0d1afa8487c3dd070e5c5"

def main():
    SIZES["hiddify-6.0.0"] = 44821426
    data = download(URL, "hiddify-6.0.0")
    if hashlib.sha256(data).hexdigest() != SHA256:
        raise RuntimeError("Hiddify archive SHA-256 mismatch")
    target = ROOT / "native/win-x64"
    target.mkdir(parents=True, exist_ok=True)
    files = {}
    required = {"HiddifyCore.exe", "hiddify-core.dll", "libcronet.dll"}
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as archive:
        for item in archive.getmembers():
            print(item.name, item.size, flush=True)
            if item.isfile():
                # Flatten to a dedicated staging directory; never trust archive paths.
                name = item.name.replace("\\", "/").split("/")[-1]
                if name in required:
                    binary = archive.extractfile(item).read()
                    (target / name).write_bytes(binary)
                    files[name] = hashlib.sha256(binary).hexdigest()
    if set(files) != required:
        raise RuntimeError("Hiddify distribution is incomplete")
    licenses = target / "licenses"
    licenses.mkdir(exist_ok=True)
    with urlopen("https://raw.githubusercontent.com/hiddify/hiddify-core/v6.0.0/LICENSE.md", timeout=30) as response:
        (licenses / "Hiddify-LICENSE.txt").write_bytes(response.read())
    manifest_path = ROOT / "native/hashes.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["hiddify"] = "6.0.0"
    manifest["files"].update(files)
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print("Hiddify installed and hashed. No core started.", flush=True)

if __name__ == "__main__":
    main()
